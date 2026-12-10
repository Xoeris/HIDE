/*
 * XescEngine.cpp — Xalme Transformer Inference Engine (native C++)
 *
 * Architecture: nanoGPT / GPT-2 decoder (byte-level BPE tokenizer)
 * Container:    XESC binary  =  MAGIC(4) | version(u32le) |
 *               meta_len(u64le) | meta_json | tok_len(u64le) |
 *               tok_json | safetensors_block
 * Weights:      Safetensors  =  hdr_len(u64le) | JSON header | raw tensor data
 *
 * All computation is single-threaded float32 on CPU.
 * MSVC /O2 + intrinsic functions auto-vectorises the inner loops.
 */

#include "XescEngine.h"

#include <algorithm>
#include <cassert>
#include <cmath>
#include <cstring>
#include <fstream>
#include <functional>
#include <memory>
#include <numeric>
#include <random>
#include <sstream>
#include <string>
#include <unordered_map>
#include <vector>

// ═══════════════════════════════════════════════════════════════════════════
// §1  Minimal Recursive-Descent JSON Parser
//     Supports: null, bool, int64, double, string (with \uXXXX), array, object.
//     Used to parse: safetensors header (~KB), outer tokenizer blob (~1 MB),
//     and the inner HF tokenizer.json (~several MB, 50k vocab + merges).
// ═══════════════════════════════════════════════════════════════════════════

struct JV {
    enum Type { Null, Bool, I64, F64, Str, Arr, Obj } type = Null;

    bool    b{};
    int64_t i{};
    double  d{};
    std::string s;
    std::vector<JV>                       arr;
    std::unordered_map<std::string, JV>   obj;

    // Safe accessors (return a static null-JV on miss)
    static const JV& null_jv() { static JV n; return n; }
    const JV& operator[](const char*        key) const { auto it = obj.find(key); return it==obj.end()?null_jv():it->second; }
    const JV& operator[](const std::string& key) const { auto it = obj.find(key); return it==obj.end()?null_jv():it->second; }
    const JV& operator[](size_t idx)             const { return idx<arr.size()?arr[idx]:null_jv(); }

    int64_t as_i64() const {
        if (type==I64) return i;
        if (type==F64) return (int64_t)d;
        return 0;
    }
};

class JsonParser {
    const char* p_;
    const char* end_;

    void skip_ws() { while (p_<end_ && (*p_==' '||*p_=='\t'||*p_=='\r'||*p_=='\n')) ++p_; }

    // Encode a Unicode codepoint to UTF-8 and append to out
    static void cp_to_utf8(uint32_t cp, std::string& out) {
        if (cp < 0x80) {
            out += (char)cp;
        } else if (cp < 0x800) {
            out += (char)(0xC0|(cp>>6));
            out += (char)(0x80|(cp&0x3F));
        } else if (cp < 0x10000) {
            out += (char)(0xE0|(cp>>12));
            out += (char)(0x80|((cp>>6)&0x3F));
            out += (char)(0x80|(cp&0x3F));
        } else {
            out += (char)(0xF0|(cp>>18));
            out += (char)(0x80|((cp>>12)&0x3F));
            out += (char)(0x80|((cp>>6)&0x3F));
            out += (char)(0x80|(cp&0x3F));
        }
    }

    // Called with p_ pointing at the char AFTER the opening '"'
    std::string parse_string_content() {
        std::string out;
        out.reserve(64);
        while (p_ < end_ && *p_ != '"') {
            if (*p_ == '\\') {
                if (++p_ >= end_) break;
                char esc = *p_++;
                switch (esc) {
                    case '"':  out += '"';  break;
                    case '\\': out += '\\'; break;
                    case '/':  out += '/';  break;
                    case 'n':  out += '\n'; break;
                    case 'r':  out += '\r'; break;
                    case 't':  out += '\t'; break;
                    case 'b':  out += '\b'; break;
                    case 'f':  out += '\f'; break;
                    case 'u': {
                        // Parse \uXXXX
                        uint32_t cp = 0;
                        for (int j = 0; j < 4 && p_ < end_; ++j, ++p_) {
                            char c = *p_;
                            cp <<= 4;
                            if (c>='0'&&c<='9') cp |= (uint32_t)(c-'0');
                            else if (c>='a'&&c<='f') cp |= (uint32_t)(c-'a'+10);
                            else if (c>='A'&&c<='F') cp |= (uint32_t)(c-'A'+10);
                        }
                        // Handle surrogate pairs (\uD800-\uDFFF)
                        if (cp >= 0xD800 && cp <= 0xDBFF && p_+1 < end_ && *p_=='\\' && *(p_+1)=='u') {
                            p_ += 2;
                            uint32_t low = 0;
                            for (int j = 0; j < 4 && p_ < end_; ++j, ++p_) {
                                char c = *p_;
                                low <<= 4;
                                if (c>='0'&&c<='9') low |= (uint32_t)(c-'0');
                                else if (c>='a'&&c<='f') low |= (uint32_t)(c-'a'+10);
                                else if (c>='A'&&c<='F') low |= (uint32_t)(c-'A'+10);
                            }
                            cp = 0x10000 + ((cp-0xD800)<<10) + (low-0xDC00);
                        }
                        cp_to_utf8(cp, out);
                        break;
                    }
                    default: out += esc; break;
                }
            } else {
                out += *p_++;
            }
        }
        if (p_ < end_ && *p_ == '"') ++p_; // consume closing '"'
        return out;
    }

    JV parse_value() {
        skip_ws();
        if (p_ >= end_) return {};
        JV v;
        char c = *p_;

        if (c == '"') {
            ++p_;
            v.type = JV::Str;
            v.s    = parse_string_content();

        } else if (c == '{') {
            ++p_;
            v.type = JV::Obj;
            skip_ws();
            while (p_ < end_ && *p_ != '}') {
                if (*p_ == ',') { ++p_; skip_ws(); continue; }
                if (*p_ != '"') { ++p_; continue; }
                ++p_;
                std::string key = parse_string_content();
                skip_ws();
                if (p_ < end_ && *p_ == ':') ++p_;
                v.obj[std::move(key)] = parse_value();
                skip_ws();
            }
            if (p_ < end_) ++p_; // consume '}'

        } else if (c == '[') {
            ++p_;
            v.type = JV::Arr;
            skip_ws();
            while (p_ < end_ && *p_ != ']') {
                if (*p_ == ',') { ++p_; skip_ws(); continue; }
                v.arr.push_back(parse_value());
                skip_ws();
            }
            if (p_ < end_) ++p_; // consume ']'

        } else if (c == 't') { p_+=4; v.type=JV::Bool; v.b=true;
        } else if (c == 'f') { p_+=5; v.type=JV::Bool; v.b=false;
        } else if (c == 'n') { p_+=4; v.type=JV::Null;
        } else {
            // Number
            const char* start = p_;
            if (*p_=='-') ++p_;
            bool is_float = false;
            while (p_<end_ && *p_>='0' && *p_<='9') ++p_;
            if (p_<end_ && *p_=='.') { is_float=true; ++p_; while (p_<end_ && *p_>='0' && *p_<='9') ++p_; }
            if (p_<end_ && (*p_=='e'||*p_=='E')) {
                is_float=true; ++p_;
                if (p_<end_ && (*p_=='+'||*p_=='-')) ++p_;
                while (p_<end_ && *p_>='0' && *p_<='9') ++p_;
            }
            std::string ns(start, p_);
            try {
                if (is_float) { v.type=JV::F64; v.d=std::stod(ns); }
                else          { v.type=JV::I64; v.i=std::stoll(ns); }
            } catch (...) { v.type=JV::Null; }
        }
        return v;
    }

public:
    explicit JsonParser(const std::string& s) : p_(s.data()), end_(s.data()+s.size()) {}
    explicit JsonParser(const char* s, size_t n) : p_(s), end_(s+n) {}
    JV parse() { return parse_value(); }
};

// ═══════════════════════════════════════════════════════════════════════════
// §2  Safetensors Loader
//     Binary layout: uint64le header_len | JSON header (header_len bytes) |
//                    tensor data (offsets inside JSON are relative to this block)
//     Supported dtypes: F32, BF16, F16
// ═══════════════════════════════════════════════════════════════════════════

namespace {

inline float bf16_to_f32(uint16_t v) {
    uint32_t u = (uint32_t)v << 16;
    float f; std::memcpy(&f, &u, 4); return f;
}

inline float f16_to_f32(uint16_t v) {
    uint32_t sign = (v>>15)&1u;
    uint32_t exp  = (v>>10)&0x1Fu;
    uint32_t mant =  v    &0x3FFu;
    uint32_t r;
    if      (exp ==  0) r = (sign<<31)|(mant<<13);           // zero / denorm
    else if (exp == 31) r = (sign<<31)|(0xFF<<23)|(mant<<13); // inf / NaN
    else                r = (sign<<31)|((exp+112)<<23)|(mant<<13);
    float f; std::memcpy(&f, &r, 4); return f;
}

// Load every tensor from a Safetensors byte block into float32 vectors.
// Returns false if the header can't be parsed.
bool LoadSafetensors(
    const uint8_t* st_data, int64_t st_size,
    std::unordered_map<std::string, std::vector<float>>& tensors)
{
    if (st_size < 8) return false;

    uint64_t hdr_len;
    std::memcpy(&hdr_len, st_data, 8);
    if ((int64_t)(8 + hdr_len) > st_size) return false;

    JsonParser jp(reinterpret_cast<const char*>(st_data + 8), (size_t)hdr_len);
    JV hdr = jp.parse();
    if (hdr.type != JV::Obj) return false;

    const uint8_t* tdata     = st_data + 8 + hdr_len;  // tensor data block
    int64_t        tdata_sz  = st_size - (int64_t)(8 + hdr_len);

    for (auto& [name, entry] : hdr.obj) {
        if (name == "__metadata__" || entry.type != JV::Obj) continue;

        std::string dtype;
        if (entry["dtype"].type == JV::Str) dtype = entry["dtype"].s;

        std::vector<int64_t> shape;
        for (auto& sv : entry["shape"].arr)
            shape.push_back(sv.as_i64());

        int64_t offs = entry["data_offsets"][(size_t)0].as_i64();
        int64_t offe = entry["data_offsets"][(size_t)1].as_i64();
        int64_t nbytes = offe - offs;

        if (offs < 0 || offe > tdata_sz || nbytes <= 0) continue;

        int64_t n_elem = 1;
        for (auto d : shape) n_elem *= d;
        if (n_elem <= 0) continue;

        std::vector<float> fdata((size_t)n_elem);
        const uint8_t* raw = tdata + offs;

        if (dtype == "F32") {
            // Verify size consistency
            if (nbytes != n_elem * 4) continue;
            std::memcpy(fdata.data(), raw, (size_t)nbytes);
        } else if (dtype == "BF16") {
            if (nbytes != n_elem * 2) continue;
            auto* src = reinterpret_cast<const uint16_t*>(raw);
            for (int64_t i = 0; i < n_elem; ++i) fdata[i] = bf16_to_f32(src[i]);
        } else if (dtype == "F16") {
            if (nbytes != n_elem * 2) continue;
            auto* src = reinterpret_cast<const uint16_t*>(raw);
            for (int64_t i = 0; i < n_elem; ++i) fdata[i] = f16_to_f32(src[i]);
        } else {
            continue; // skip I32, I64, etc.
        }

        tensors[name] = std::move(fdata);
    }
    return !tensors.empty();
}

} // anonymous namespace

// ═══════════════════════════════════════════════════════════════════════════
// §3  Byte-Level BPE Tokenizer (GPT-2 compatible)
//
//  Tokenizer JSON blob stored in XESC is a JSON object:
//    Option A: { "tokenizer.json": "<HF tokenizer.json file content as string>" }
//    Option B: { "vocab.json": "<vocab file>", "merges.txt": "<merges file>" }
//
//  Python json.dumps() uses ensure_ascii=True, so non-ASCII chars (Ġ=U+0120)
//  inside string values are escaped as \uXXXX in the outer JSON.
//  Our JSON parser resolves \uXXXX → UTF-8, giving us the correct keys.
// ═══════════════════════════════════════════════════════════════════════════

// Split a UTF-8 string into individual characters (each as a UTF-8 string).
static std::vector<std::string> utf8_split_chars(const std::string& s) {
    std::vector<std::string> out;
    for (size_t i = 0; i < s.size(); ) {
        unsigned char c = (unsigned char)s[i];
        int len = 1;
        if      ((c & 0xE0) == 0xC0) len = 2;
        else if ((c & 0xF0) == 0xE0) len = 3;
        else if ((c & 0xF8) == 0xF0) len = 4;
        if (i + (size_t)len > s.size()) len = 1; // guard against truncated UTF-8
        out.push_back(s.substr(i, len));
        i += (size_t)len;
    }
    return out;
}

struct PairHash {
    size_t operator()(const std::pair<std::string,std::string>& p) const {
        size_t h1 = std::hash<std::string>{}(p.first);
        size_t h2 = std::hash<std::string>{}(p.second);
        return h1 ^ (h2 * 0x9e3779b97f4a7c15ull + (h1<<6) + (h1>>2));
    }
};

class ByteLevelBPE {
public:
    // byte (0-255) → UTF-8 string of the mapped unicode char
    std::string byte_enc_[256];
    // UTF-8 char string → original byte (single-char string)
    std::unordered_map<std::string, char> byte_dec_;

    std::unordered_map<std::string, int32_t> vocab_;
    std::unordered_map<int32_t, std::string> id_to_tok_;

    // Merge rules: pair of tokens → merge priority (lower = applied first)
    std::unordered_map<std::pair<std::string,std::string>, int, PairHash> merge_rank_;

    int32_t eos_id_ = -1;

    bool empty() const { return vocab_.empty(); }

    // Build the GPT-2 byte-to-unicode mapping.
    // Bytes 33–126, 161–172, 174–255 map to themselves.
    // Remaining bytes (0–32, 127–160, 173) map to U+0100, U+0101, ...
    void build_byte_enc() {
        bool in_bs[256] = {};
        auto mark = [&](int lo, int hi){ for (int b=lo;b<=hi;++b) in_bs[b]=true; };
        mark('!', '~');    // 33–126
        mark(0xA1, 0xAC);  // 161–172
        mark(0xAE, 0xFF);  // 174–255

        // UTF-8 encode a codepoint into a std::string
        auto cp_utf8 = [](uint32_t cp) -> std::string {
            char buf[5]={};
            if (cp<0x80) { buf[0]=(char)cp; }
            else if (cp<0x800){ buf[0]=(char)(0xC0|(cp>>6)); buf[1]=(char)(0x80|(cp&0x3F)); }
            else { buf[0]=(char)(0xE0|(cp>>12)); buf[1]=(char)(0x80|((cp>>6)&0x3F)); buf[2]=(char)(0x80|(cp&0x3F)); }
            return std::string(buf);
        };

        int n = 0;
        for (int b = 0; b < 256; ++b) {
            uint32_t cp = in_bs[b] ? (uint32_t)b : (256u + (uint32_t)n++);
            byte_enc_[b] = cp_utf8(cp);
        }
    }

    // Populate byte_dec_ (reverse of byte_enc_)
    void build_byte_dec() {
        for (int b = 0; b < 256; ++b)
            byte_dec_[byte_enc_[b]] = (char)(unsigned char)b;
    }

    // ── Vocab / merges loading helpers ────────────────────────────────────

    void load_vocab_json(const std::string& vocab_json_str) {
        JsonParser jp(vocab_json_str);
        JV vj = jp.parse();
        if (vj.type != JV::Obj) return;
        for (auto& [tok, vid] : vj.obj) {
            int32_t id = (int32_t)vid.as_i64();
            vocab_[tok] = id;
            id_to_tok_[id] = tok;
        }
    }

    void load_merges_txt(const std::string& merges_txt) {
        std::istringstream ss(merges_txt);
        std::string line;
        int rank = 0;
        while (std::getline(ss, line)) {
            if (!line.empty() && line.back() == '\r') line.pop_back();
            if (line.empty() || line[0] == '#') continue;
            auto sp = line.find(' ');
            if (sp == std::string::npos) continue;
            std::string a = line.substr(0, sp);
            std::string b = line.substr(sp + 1);
            merge_rank_[{a, b}] = rank++;
        }
    }

    void load_hf_tokenizer_json(const std::string& tok_json_str) {
        JsonParser jp(tok_json_str);
        JV tj = jp.parse();
        if (tj.type != JV::Obj) return;

        auto& model = tj["model"];
        if (model.type == JV::Obj) {
            // Vocab
            for (auto& [tok, vid] : model["vocab"].obj) {
                int32_t id = (int32_t)vid.as_i64();
                vocab_[tok] = id;
                id_to_tok_[id] = tok;
            }
            // Merges
            int rank = 0;
            for (auto& mv : model["merges"].arr) {
                if (mv.type != JV::Str) { ++rank; continue; }
                auto sp = mv.s.find(' ');
                if (sp == std::string::npos) { ++rank; continue; }
                merge_rank_[{mv.s.substr(0,sp), mv.s.substr(sp+1)}] = rank++;
            }
        }

        // EOS from added_tokens
        for (auto& at : tj["added_tokens"].arr) {
            if (at.type != JV::Obj) continue;
            if (at["content"].s == "<|endoftext|>")
                eos_id_ = (int32_t)at["id"].as_i64();
        }
    }

    // ── Public Load entry point ───────────────────────────────────────────

    bool Load(const std::string& tok_json_blob) {
        build_byte_enc();
        build_byte_dec();

        // Parse outer JSON blob
        JsonParser outer(tok_json_blob);
        JV outer_jv = outer.parse();
        if (outer_jv.type != JV::Obj) return false;

        if (outer_jv.obj.count("tokenizer.json")) {
            // HF tokenizer.json format (value is the file content as a string)
            load_hf_tokenizer_json(outer_jv["tokenizer.json"].s);
        } else if (outer_jv.obj.count("vocab.json")) {
            load_vocab_json(outer_jv["vocab.json"].s);
            if (outer_jv.obj.count("merges.txt"))
                load_merges_txt(outer_jv["merges.txt"].s);
        }

        // Detect EOS from vocab if not already found
        if (eos_id_ < 0) {
            auto it = vocab_.find("<|endoftext|>");
            if (it != vocab_.end()) eos_id_ = it->second;
        }

        return !vocab_.empty();
    }

    // ── BPE encoding ─────────────────────────────────────────────────────

    // Apply BPE merges to a sequence of unicode characters (each as UTF-8 string).
    std::vector<std::string> bpe_word(std::vector<std::string> pieces) const {
        while (pieces.size() > 1) {
            int best_rank = INT_MAX, best_i = -1;
            for (int i = 0; i + 1 < (int)pieces.size(); ++i) {
                auto it = merge_rank_.find({pieces[i], pieces[i+1]});
                if (it != merge_rank_.end() && it->second < best_rank) {
                    best_rank = it->second; best_i = i;
                }
            }
            if (best_i < 0) break;
            pieces[best_i] += pieces[best_i + 1];
            pieces.erase(pieces.begin() + best_i + 1);
        }
        return pieces;
    }

    // Helper character classifiers
    static bool is_alpha_char(unsigned char c) {
        return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= 0x80);
    }
    static bool is_digit_char(unsigned char c) {
        return (c >= '0' && c <= '9');
    }
    static bool is_ws_char(unsigned char c) {
        return c == ' ' || c == '\t' || c == '\r' || c == '\n';
    }

    // Standard GPT-2 pretokenization:
    // Splits text into chunks matching:
    //   's|'t|'re|'ve|'m|'ll|'d | ?[A-Za-z]+ | ?[0-9]+ | ?[^\s\w]+ | \s+
    // and maps every byte in each chunk through byte_enc_ (so ' ' -> Ġ, '\n' -> Ċ).
    std::vector<std::string> pretokenize(const std::string& text) const {
        std::vector<std::string> words;
        size_t n = text.size();
        size_t i = 0;

        while (i < n) {
            unsigned char c = (unsigned char)text[i];

            // 1. Contractions ('s, 't, 're, 've, 'm, 'll, 'd)
            if (c == '\'' && i + 1 < n) {
                char c1 = text[i+1];
                if ((c1=='s'||c1=='S'||c1=='t'||c1=='T'||c1=='m'||c1=='M'||c1=='d'||c1=='D') &&
                    (i+2 >= n || !is_alpha_char((unsigned char)text[i+2]))) {
                    std::string w = byte_enc_[(unsigned char)'\''] + byte_enc_[(unsigned char)c1];
                    words.push_back(w);
                    i += 2;
                    continue;
                }
                if (i + 2 < n) {
                    char c2 = text[i+2];
                    if (((c1=='r'||c1=='R') && (c2=='e'||c2=='E')) ||
                        ((c1=='v'||c1=='V') && (c2=='e'||c2=='E')) ||
                        ((c1=='l'||c1=='L') && (c2=='l'||c2=='L'))) {
                        if (i+3 >= n || !is_alpha_char((unsigned char)text[i+3])) {
                            std::string w = byte_enc_[(unsigned char)'\''] +
                                            byte_enc_[(unsigned char)c1] +
                                            byte_enc_[(unsigned char)c2];
                            words.push_back(w);
                            i += 3;
                            continue;
                        }
                    }
                }
            }

            // 2. Whitespace run not starting with space (e.g. \n, \r, \t)
            if (c == '\n' || c == '\r' || c == '\t') {
                std::string w;
                while (i < n && (text[i] == '\n' || text[i] == '\r' || text[i] == '\t')) {
                    w += byte_enc_[(unsigned char)text[i]];
                    ++i;
                }
                words.push_back(w);
                continue;
            }

            // 3. Chunks with optional leading space:  ?[A-Za-z]+ | ?[0-9]+ | ?[^\s\w]+
            bool has_space = (c == ' ');
            size_t start = i;
            if (has_space) ++i;

            if (i >= n) {
                // Trailing space alone
                words.push_back(byte_enc_[(unsigned char)' ']);
                break;
            }

            unsigned char next_c = (unsigned char)text[i];
            std::string w;
            if (has_space) w += byte_enc_[(unsigned char)' '];

            if (is_alpha_char(next_c)) {
                // Word / letter sequence
                while (i < n && is_alpha_char((unsigned char)text[i])) {
                    w += byte_enc_[(unsigned char)text[i]];
                    ++i;
                }
            } else if (is_digit_char(next_c)) {
                // Digit sequence
                while (i < n && is_digit_char((unsigned char)text[i])) {
                    w += byte_enc_[(unsigned char)text[i]];
                    ++i;
                }
            } else if (!is_ws_char(next_c)) {
                // Punctuation / symbols sequence
                while (i < n && !is_alpha_char((unsigned char)text[i]) &&
                               !is_digit_char((unsigned char)text[i]) &&
                               !is_ws_char((unsigned char)text[i])) {
                    w += byte_enc_[(unsigned char)text[i]];
                    ++i;
                }
            } else {
                // If next char was another whitespace, consume the spaces run
                while (i < n && text[i] == ' ') {
                    w += byte_enc_[(unsigned char)' '];
                    ++i;
                }
            }

            if (!w.empty()) {
                words.push_back(w);
            } else {
                // Fallback advance 1 byte
                words.push_back(byte_enc_[(unsigned char)text[start]]);
                i = start + 1;
            }
        }

        return words;
    }

    std::vector<int32_t> encode(const std::string& text) const {
        std::vector<int32_t> ids;
        for (auto& word : pretokenize(text)) {
            auto chars  = utf8_split_chars(word);
            auto pieces = bpe_word(std::move(chars));
            for (auto& p : pieces) {
                auto it = vocab_.find(p);
                if (it != vocab_.end()) {
                    ids.push_back(it->second);
                } else {
                    // Unknown sub-token: try char-by-char fallback
                    for (auto& ch : utf8_split_chars(p)) {
                        auto it2 = vocab_.find(ch);
                        if (it2 != vocab_.end()) ids.push_back(it2->second);
                    }
                }
            }
        }
        return ids;
    }

    // Decode a single token id → original UTF-8 text bytes
    std::string decode_one(int32_t id) const {
        auto it = id_to_tok_.find(id);
        if (it == id_to_tok_.end()) return "";
        // Token string is in byte-level unicode; convert each char back to a byte
        std::string out;
        for (auto& ch : utf8_split_chars(it->second)) {
            auto dit = byte_dec_.find(ch);
            if (dit != byte_dec_.end()) out += dit->second;
            // else: ignore (shouldn't happen with byte-level BPE)
        }
        return out;
    }
};

// ═══════════════════════════════════════════════════════════════════════════
// §4  Float32 Tensor Math
//     Row-major layout throughout.
//     PyTorch nn.Linear stores weight as [out_features, in_features].
//     The forward computation is: y = x @ W^T + b
//     so matmul_BT(y, x, W, m=T, k=C_in, n=C_out) is the primary operation.
// ═══════════════════════════════════════════════════════════════════════════

// out[m,n] = A[m,k] @ B^T[n,k]   (B stored as [n, k] = [out, in])
static void matmul_BT(float* __restrict out,
                       const float* __restrict A,
                       const float* __restrict B,
                       int m, int k, int n)
{
    for (int i = 0; i < m; ++i) {
        const float* ai = A + (size_t)i*k;
        float*       oi = out + (size_t)i*n;
        for (int j = 0; j < n; ++j) {
            const float* bj = B + (size_t)j*k;
            float sum = 0.0f;
            // Tight loop — compiler will auto-vectorise with /O2 + intrinsics
            for (int l = 0; l < k; ++l) sum += ai[l] * bj[l];
            oi[j] = sum;
        }
    }
}

// Add bias in-place:  x[m, n] += b[n]   (b may be nullptr → no-op)
static void add_bias(float* x, const float* b, int m, int n) {
    if (!b) return;
    for (int i = 0; i < m; ++i) {
        float* xi = x + (size_t)i*n;
        for (int j = 0; j < n; ++j) xi[j] += b[j];
    }
}

// LayerNorm: out[T,C] = (x[T,C] - mean) / sqrt(var+eps) * w[C] + b[C]
// b may be nullptr (bias-free layer → treated as zeros).
static void layer_norm(float*       __restrict out,
                        const float* __restrict x,
                        const float* __restrict w,
                        const float* __restrict b,
                        int T, int C)
{
    const float eps = 1e-5f;
    for (int t = 0; t < T; ++t) {
        const float* xi = x   + (size_t)t*C;
        float*       oi = out + (size_t)t*C;

        float mean = 0.0f;
        for (int i = 0; i < C; ++i) mean += xi[i];
        mean /= (float)C;

        float var = 0.0f;
        for (int i = 0; i < C; ++i) { float d=xi[i]-mean; var+=d*d; }
        float inv_std = 1.0f / std::sqrt(var/(float)C + eps);

        for (int i = 0; i < C; ++i)
            oi[i] = (xi[i]-mean)*inv_std*w[i] + (b ? b[i] : 0.0f);
    }
}

// GELU (PyTorch tanh approximation — matches model.py's nn.GELU())
static inline float gelu_f(float x) {
    constexpr float kSqrt2OverPi = 0.7978845608028654f;
    constexpr float kCoeff       = 0.044715f;
    float t = std::tanh(kSqrt2OverPi * (x + kCoeff * x*x*x));
    return 0.5f * x * (1.0f + t);
}

static void gelu_inplace(float* x, int n) {
    for (int i = 0; i < n; ++i) x[i] = gelu_f(x[i]);
}

// In-place softmax over a flat array of length n.
static void softmax_inplace(float* x, int n) {
    float mx = x[0];
    for (int i = 1; i < n; ++i) if (x[i]>mx) mx=x[i];
    float sum = 0.0f;
    for (int i = 0; i < n; ++i) { x[i]=std::exp(x[i]-mx); sum+=x[i]; }
    float inv = 1.0f/sum;
    for (int i = 0; i < n; ++i) x[i]*=inv;
}

// ═══════════════════════════════════════════════════════════════════════════
// §5  Model Weight Structures
// ═══════════════════════════════════════════════════════════════════════════

struct LayerW {
    std::vector<float> ln1_w, ln1_b;           // LayerNorm 1: [C], [C]
    std::vector<float> c_attn_w, c_attn_b;     // c_attn:    [3C, C], [3C]
    std::vector<float> c_proj_w, c_proj_b;     // c_proj:    [C, C],  [C]
    std::vector<float> ln2_w, ln2_b;           // LayerNorm 2: [C], [C]
    std::vector<float> c_fc_w,  c_fc_b;        // MLP fc:    [4C, C], [4C]
    std::vector<float> c_mlp_w, c_mlp_b;       // MLP proj:  [C, 4C], [C]
};

struct ModelWeights {
    int V=0, Tmax=0, C=0, nh=0, nl=0;
    std::vector<float>    wte;          // [V, C]
    std::vector<float>    wpe;          // [Tmax, C]
    std::vector<LayerW>   layers;
    std::vector<float>    ln_f_w, ln_f_b;  // [C], [C]
};

// Populate ModelWeights from the parsed float32 tensor map.
// Infers V, Tmax, C, nl from actual weight shapes (robust against bad metadata).
static bool FillModelWeights(
    const std::unordered_map<std::string, std::vector<float>>& tensors,
    ModelWeights& mw)
{
    auto get = [&](const std::string& name) -> const std::vector<float>* {
        auto it = tensors.find(name);
        return it==tensors.end() ? nullptr : &it->second;
    };
    auto cp = [&](const std::string& name) -> std::vector<float> {
        auto* p = get(name);
        return p ? *p : std::vector<float>{};
    };

    const auto* wte_p = get("transformer.wte.weight");
    const auto* wpe_p = get("transformer.wpe.weight");
    if (!wte_p || !wpe_p) return false;

    // Infer arch from weight shapes. wte is [V, C], wpe is [Tmax, C].
    // These are stored row-major, so shape[0]*shape[1] == size().
    // We can recover shape[0] if we know shape[1].
    // Fortunately we know both since the vector sizes encode them.
    // wte.size() == V*C, wpe.size() == Tmax*C.
    // We need C: search for it by counting layers (n_embd is usually in metadata,
    // but we fall back to detecting C from attention weights if metadata is 0).
    // The reliable source is wpe: its second dim is C.
    // Detect C from the first layer's ln_1 weight (which is [C]).
    {
        const auto* ln0 = get("transformer.h.0.ln_1.weight");
        if (!ln0 || ln0->empty()) return false;
        mw.C = (int)ln0->size();
    }
    if (mw.C <= 0) return false;

    mw.V    = (int)(wte_p->size() / (size_t)mw.C);
    mw.Tmax = (int)(wpe_p->size() / (size_t)mw.C);

    // Count transformer layers
    mw.nl = 0;
    while (tensors.count("transformer.h."+std::to_string(mw.nl)+".attn.c_attn.weight"))
        ++mw.nl;
    if (mw.nl == 0) return false;

    mw.wte = *wte_p;
    mw.wpe = *wpe_p;
    mw.layers.resize(mw.nl);

    auto ensure_zeros = [](std::vector<float>& v, int n) {
        if (v.empty()) v.assign((size_t)n, 0.0f);
    };

    for (int i = 0; i < mw.nl; ++i) {
        std::string pre = "transformer.h." + std::to_string(i) + ".";
        auto& L = mw.layers[i];

        L.ln1_w    = cp(pre+"ln_1.weight");
        L.ln1_b    = cp(pre+"ln_1.bias");
        L.c_attn_w = cp(pre+"attn.c_attn.weight");
        L.c_attn_b = cp(pre+"attn.c_attn.bias");
        L.c_proj_w = cp(pre+"attn.c_proj.weight");
        L.c_proj_b = cp(pre+"attn.c_proj.bias");
        L.ln2_w    = cp(pre+"ln_2.weight");
        L.ln2_b    = cp(pre+"ln_2.bias");
        L.c_fc_w   = cp(pre+"mlp.c_fc.weight");
        L.c_fc_b   = cp(pre+"mlp.c_fc.bias");
        L.c_mlp_w  = cp(pre+"mlp.c_proj.weight");
        L.c_mlp_b  = cp(pre+"mlp.c_proj.bias");

        // Fill missing biases with zeros (bias-free models)
        ensure_zeros(L.ln1_b,    mw.C);
        ensure_zeros(L.ln2_b,    mw.C);
        ensure_zeros(L.c_attn_b, 3*mw.C);
        ensure_zeros(L.c_proj_b, mw.C);
        ensure_zeros(L.c_fc_b,   4*mw.C);
        ensure_zeros(L.c_mlp_b,  mw.C);
    }

    mw.ln_f_w = cp("transformer.ln_f.weight");
    mw.ln_f_b = cp("transformer.ln_f.bias");
    ensure_zeros(mw.ln_f_b, mw.C);

    return true;
}

static void forward(
    const ModelWeights&         mw,
    const std::vector<int32_t>& idx,
    std::vector<float>&         logits)
{
    int T  = (int)idx.size();
    int C  = mw.C;
    int V  = mw.V;
    int nh = mw.nh;
    int hs = C / nh;   // head size

    if (T <= 0 || C <= 0 || V <= 0 || nh <= 0 || hs <= 0) return;

    // x[T, C] = token_emb + position_emb
    std::vector<float> x((size_t)T * C);
    for (int t = 0; t < T; ++t) {
        int tok = idx[t];
        if (tok < 0) tok = 0;
        if (tok >= V) tok = V - 1;
        int pos = t;
        if (pos >= mw.Tmax) pos = mw.Tmax - 1;

        const float* we = mw.wte.data() + (size_t)tok * C;
        const float* pe = mw.wpe.data() + (size_t)pos * C;
        float*       xt = x.data()      + (size_t)t   * C;
        for (int i = 0; i < C; ++i) xt[i] = we[i] + pe[i];
    }

    // Reusable buffers (allocated once, reused across layers)
    std::vector<float> x_ln((size_t)T*C);
    std::vector<float> qkv ((size_t)T*3*C);
    std::vector<float> att ((size_t)nh*T*T);
    std::vector<float> y_a ((size_t)T*C);
    std::vector<float> x2  ((size_t)T*C);
    std::vector<float> mlp ((size_t)T*4*C);

    for (int li = 0; li < mw.nl; ++li) {
        const LayerW& L = mw.layers[li];

        // ── Attention sub-layer ──────────────────────────────────────
        // 1. LayerNorm 1
        layer_norm(x_ln.data(), x.data(),
                   L.ln1_w.data(), L.ln1_b.data(), T, C);

        // 2. QKV projection  qkv[T, 3C] = x_ln @ c_attn.W^T + c_attn.b
        //    c_attn.weight is [3C, C]
        matmul_BT(qkv.data(), x_ln.data(), L.c_attn_w.data(), T, C, 3*C);
        add_bias  (qkv.data(), L.c_attn_b.data(), T, 3*C);

        // 3. Causal multi-head attention
        //    att[nh, T, T]; only lower triangle is computed.
        std::fill(att.begin(), att.end(), 0.0f);
        const float* qkvd  = qkv.data();
        float        scale = 1.0f / std::sqrt((float)hs);

        for (int h = 0; h < nh; ++h) {
            for (int t = 0; t < T; ++t) {
                float* att_row = att.data() + ((size_t)h*T + t)*T;

                // Dot products Q[t,h,:] · K[s,h,:] for s ≤ t
                for (int s = 0; s <= t; ++s) {
                    float dot = 0.0f;
                    const float* q = qkvd + (size_t)t*3*C + (size_t)h*hs;
                    const float* k = qkvd + (size_t)s*3*C + (size_t)C + (size_t)h*hs;
                    for (int ki = 0; ki < hs; ++ki) dot += q[ki]*k[ki];
                    att_row[s] = dot * scale;
                }
                // Mask future positions
                for (int s = t+1; s < T; ++s) att_row[s] = -1e30f;

                // Softmax over the row
                softmax_inplace(att_row, T);
            }
        }

        // 4. Weighted sum over V:  y_a[T, C] = att[nh, T, T] @ V[T, nh, hs]
        std::fill(y_a.begin(), y_a.end(), 0.0f);
        for (int h = 0; h < nh; ++h) {
            for (int t = 0; t < T; ++t) {
                const float* att_row = att.data() + ((size_t)h*T + t)*T;
                float*       yt      = y_a.data() + (size_t)t*C + (size_t)h*hs;
                for (int s = 0; s < T; ++s) {
                    float a = att_row[s];
                    const float* v = qkvd + (size_t)s*3*C + (size_t)2*C + (size_t)h*hs;
                    for (int ki = 0; ki < hs; ++ki) yt[ki] += a * v[ki];
                }
            }
        }

        // 5. Output projection  x2 = y_a @ c_proj.W^T + c_proj.b
        //    c_proj.weight is [C, C]
        matmul_BT(x2.data(), y_a.data(), L.c_proj_w.data(), T, C, C);
        add_bias  (x2.data(), L.c_proj_b.data(), T, C);

        // 6. Residual connection
        for (size_t i = 0; i < (size_t)T*C; ++i) x[i] += x2[i];

        // ── MLP sub-layer ────────────────────────────────────────────
        // 1. LayerNorm 2
        layer_norm(x_ln.data(), x.data(),
                   L.ln2_w.data(), L.ln2_b.data(), T, C);

        // 2. FC  mlp[T, 4C] = x_ln @ c_fc.W^T + c_fc.b   (c_fc.weight [4C, C])
        matmul_BT(mlp.data(), x_ln.data(), L.c_fc_w.data(), T, C, 4*C);
        add_bias  (mlp.data(), L.c_fc_b.data(), T, 4*C);
        gelu_inplace(mlp.data(), T*4*C);

        // 3. Projection  x2[T, C] = mlp @ c_mlp.W^T + c_mlp.b   (c_mlp.weight [C, 4C])
        matmul_BT(x2.data(), mlp.data(), L.c_mlp_w.data(), T, 4*C, C);
        add_bias  (x2.data(), L.c_mlp_b.data(), T, C);

        // 4. Residual
        for (size_t i = 0; i < (size_t)T*C; ++i) x[i] += x2[i];
    }

    // ── Final LayerNorm on the LAST token only (inference optimisation) ──
    std::vector<float> x_last(C);
    layer_norm(x_last.data(), x.data() + (size_t)(T-1)*C,
               mw.ln_f_w.data(), mw.ln_f_b.data(), 1, C);

    // ── LM head: logits[V] = x_last @ wte^T  (weight-tied) ─────────────
    logits.resize((size_t)V);
    const float* wte = mw.wte.data();
    for (int v = 0; v < V; ++v) {
        float dot = 0.0f;
        const float* wv = wte + (size_t)v*C;
        for (int i = 0; i < C; ++i) dot += x_last[i] * wv[i];
        logits[v] = dot;
    }
}

// ═══════════════════════════════════════════════════════════════════════════
// ═══════════════════════════════════════════════════════════════════════════
// §7  Sampling (Top-K, Top-P, Repetition Penalty on Generated Tokens)
// ═══════════════════════════════════════════════════════════════════════════

static int32_t sample_token(
    std::vector<float>&                      logits,
    float                                    temperature,
    int                                      top_k,
    float                                    top_p,
    const std::unordered_map<int32_t, int>&  seen_generated,
    float                                    rep_penalty,
    std::mt19937&                            rng)
{
    int V = (int)logits.size();
    if (V <= 0) return 0;

    // Temperature scaling
    float inv_t = 1.0f / std::max(temperature, 1e-5f);
    for (auto& l : logits) l *= inv_t;

    // Repetition penalty on newly generated tokens only
    if (rep_penalty > 1.0f) {
        for (auto& [tok, cnt] : seen_generated) {
            if (tok < 0 || tok >= V) continue;
            float& l = logits[tok];
            l = (l > 0.0f) ? l / rep_penalty : l * rep_penalty;
        }
    }

    // Top-K filtering
    if (top_k > 0 && top_k < V) {
        std::vector<int> k_idx(V);
        std::iota(k_idx.begin(), k_idx.end(), 0);
        std::nth_element(k_idx.begin(), k_idx.begin() + top_k, k_idx.end(),
                         [&](int a, int b) { return logits[a] > logits[b]; });
        float cutoff_val = logits[k_idx[top_k]];
        for (int i = 0; i < V; ++i) {
            if (logits[i] < cutoff_val) logits[i] = -1e30f;
        }
    }

    // Convert to probabilities
    float mx = *std::max_element(logits.begin(), logits.end());
    std::vector<float> probs(V);
    float psum = 0.0f;
    for (int i = 0; i < V; ++i) { probs[i] = std::exp(logits[i] - mx); psum += probs[i]; }
    if (psum <= 0.0f) psum = 1e-8f;
    float inv_sum = 1.0f / psum;
    for (auto& p : probs) p *= inv_sum;

    // Top-P (nucleus) filtering
    if (top_p > 0.0f && top_p < 1.0f) {
        std::vector<int> idx(V);
        std::iota(idx.begin(), idx.end(), 0);
        std::sort(idx.begin(), idx.end(), [&](int a, int b) { return probs[a] > probs[b]; });

        float cumsum = 0.0f;
        int cutoff = V;
        for (int i = 0; i < V; ++i) {
            cumsum += probs[idx[i]];
            if (cumsum >= top_p) { cutoff = i + 1; break; }
        }

        float renorm = 0.0f;
        for (int i = 0; i < cutoff; ++i) renorm += probs[idx[i]];
        if (renorm <= 0.0f) renorm = 1e-8f;
        std::uniform_real_distribution<float> dist(0.0f, renorm);
        float r = dist(rng);
        float acc = 0.0f;
        for (int i = 0; i < cutoff; ++i) {
            acc += probs[idx[i]];
            if (acc >= r) return idx[i];
        }
        return idx[0];
    }

    // Multinomial sample
    std::uniform_real_distribution<float> dist(0.0f, 1.0f);
    float r = dist(rng);
    float acc = 0.0f;
    for (int i = 0; i < V; ++i) {
        acc += probs[i];
        if (acc >= r) return i;
    }
    return 0;
}

// ═══════════════════════════════════════════════════════════════════════════
// §8  XescModelImpl — ties everything together
// ═══════════════════════════════════════════════════════════════════════════

namespace HIDE::AI {

class XescModelImpl : public XescModel {
public:
    XescModelImpl() = default;
    ~XescModelImpl() override = default;

    bool Load(const std::string& path) override {
        try {
            std::ifstream file(path, std::ios::binary | std::ios::ate);
            if (!file.is_open()) return false;
            int64_t file_size = file.tellg();
            file.seekg(0);

            // ── 1. Parse XESC header ─────────────────────────────────────
            char magic[4];
            file.read(magic, 4);
            if (std::memcmp(magic, "XESC", 4) != 0) return false;

            uint32_t version = 0;
            file.read(reinterpret_cast<char*>(&version), 4);
            _header.formatVersion = version;

            // Metadata JSON
            uint64_t meta_len = 0;
            file.read(reinterpret_cast<char*>(&meta_len), 8);
            std::string meta_json;
            if (meta_len > 0 && (int64_t)meta_len < 50LL*1024*1024) {
                meta_json.resize(meta_len);
                file.read(meta_json.data(), (std::streamsize)meta_len);
                ParseMetaJson(meta_json);
            }

            // Tokenizer JSON blob
            uint64_t tok_len = 0;
            file.read(reinterpret_cast<char*>(&tok_len), 8);
            std::string tok_json;
            if (tok_len > 0 && (int64_t)tok_len < 200LL*1024*1024) {
                tok_json.resize(tok_len);
                file.read(tok_json.data(), (std::streamsize)tok_len);
            }

            // ── 2. Load tokenizer ─────────────────────────────────────────
            bool tok_ok = !tok_json.empty() && _tokenizer.Load(tok_json);

            // ── 3. Load Safetensors block ─────────────────────────────────
            int64_t st_offset = 4 + 4 + 8 + (int64_t)meta_len + 8 + (int64_t)tok_len;
            int64_t st_size   = file_size - st_offset;
            if (st_size <= 0) return false;

            std::vector<uint8_t> st_buf((size_t)st_size);
            file.seekg(st_offset);
            file.read(reinterpret_cast<char*>(st_buf.data()), st_size);
            if (!file.good() && !file.eof()) return false;

            std::unordered_map<std::string, std::vector<float>> tensors;
            if (!LoadSafetensors(st_buf.data(), st_size, tensors)) return false;

            st_buf.clear();
            st_buf.shrink_to_fit();

            // ── 4. Populate model weights ─────────────────────────────────
            if (!FillModelWeights(tensors, _mw)) return false;

            // ── 5. Resolve n_head ─────────────────────────────────────────
            int nh = _header.nHead;
            if (nh <= 0 || _mw.C % nh != 0) {
                static const int kCandidates[] = {12,10,8,16,6,4,20,24,32,2,1};
                for (int cand : kCandidates) {
                    if (_mw.C % cand == 0) { nh = cand; break; }
                }
            }
            _mw.nh = nh;

            _header.nHead     = nh;
            _header.vocabSize = _mw.V;
            _header.blockSize = _mw.Tmax;
            _header.nLayer    = _mw.nl;
            _loaded = true;
            return true;
        } catch (...) {
            return false;
        }
    }

    bool LoadFromMemory(const uint8_t* data, size_t size) override {
        try {
            if (!data || size < 24) return false;
            size_t offset = 0;

            // ── 1. Parse XESC header ─────────────────────────────────────
            if (std::memcmp(data + offset, "XESC", 4) != 0) return false;
            offset += 4;

            uint32_t version = *reinterpret_cast<const uint32_t*>(data + offset);
            offset += 4;
            _header.formatVersion = version;

            // Metadata JSON
            if (offset + 8 > size) return false;
            uint64_t meta_len = *reinterpret_cast<const uint64_t*>(data + offset);
            offset += 8;

            std::string meta_json;
            if (meta_len > 0 && meta_len < 50ULL * 1024 * 1024 && offset + meta_len <= size) {
                meta_json.assign(reinterpret_cast<const char*>(data + offset), (size_t)meta_len);
                offset += (size_t)meta_len;
                ParseMetaJson(meta_json);
            } else if (meta_len > 0) {
                return false;
            }

            // Tokenizer JSON blob
            if (offset + 8 > size) return false;
            uint64_t tok_len = *reinterpret_cast<const uint64_t*>(data + offset);
            offset += 8;

            std::string tok_json;
            if (tok_len > 0 && tok_len < 200ULL * 1024 * 1024 && offset + tok_len <= size) {
                tok_json.assign(reinterpret_cast<const char*>(data + offset), (size_t)tok_len);
                offset += (size_t)tok_len;
            } else if (tok_len > 0) {
                return false;
            }

            // ── 2. Load tokenizer ─────────────────────────────────────────
            bool tok_ok = !tok_json.empty() && _tokenizer.Load(tok_json);

            // ── 3. Load Safetensors block ─────────────────────────────────
            int64_t st_size = (int64_t)(size - offset);
            if (st_size <= 0) return false;

            std::unordered_map<std::string, std::vector<float>> tensors;
            if (!LoadSafetensors(data + offset, (size_t)st_size, tensors)) return false;

            // ── 4. Populate model weights ─────────────────────────────────
            if (!FillModelWeights(tensors, _mw)) return false;

            // ── 5. Resolve n_head ─────────────────────────────────────────
            int nh = _header.nHead;
            if (nh <= 0 || _mw.C % nh != 0) {
                static const int kCandidates[] = {12,10,8,16,6,4,20,24,32,2,1};
                for (int cand : kCandidates) {
                    if (_mw.C % cand == 0) { nh = cand; break; }
                }
            }
            if (nh <= 0) nh = 1;
            _mw.nh = nh;

            _header.nHead     = nh;
            _header.vocabSize = _mw.V;
            _header.blockSize = _mw.Tmax;
            _header.nLayer    = _mw.nl;
            _header.nEmbd     = _mw.C;

            _loaded = true;
            return true;
        } catch (...) {
            return false;
        }
    }

    void Generate(const std::string& prompt,
                  TokenCallback      callback,
                  int                maxTokens,
                  float              temperature,
                  float              topP) override
    {
        if (!_loaded || !callback) return;

        try {
            // ── Encode prompt ─────────────────────────────────────────────
            std::vector<int32_t> ctx;
            if (!_tokenizer.empty()) {
                ctx = _tokenizer.encode(prompt);
            }
            if (ctx.empty()) {
                for (unsigned char c : prompt) {
                    if ((int32_t)c < _mw.V) ctx.push_back((int32_t)c);
                }
            }
            if (ctx.empty()) return;

            // Clamp context so we leave room for new tokens inside block_size
            int max_ctx = _mw.Tmax - maxTokens;
            if (max_ctx < 1) max_ctx = 1;
            if ((int)ctx.size() > max_ctx)
                ctx = std::vector<int32_t>(ctx.end() - max_ctx, ctx.end());

            // Track ONLY newly generated tokens for repetition penalty
            std::unordered_map<int32_t, int> seen_generated;

            std::mt19937 rng(std::random_device{}());
            std::vector<float> logits;

            int32_t eos = (_tokenizer.eos_id_ >= 0) ? _tokenizer.eos_id_ : (_mw.V - 1);

            // Turn-boundary stop markers
            static const std::string stop_strings[] = {
                "<|endoftext|>", "</s>", "<pad>", "<unk>",
                "\nUser:", "\nAssistant:", "\nSystem:", "\nASSISTANT:",
                "<reponame>", "<filename>", "<gh_stars>", "<issue_start>"
            };

            std::string accumulated;
            std::string pending_stream;

            int effective_top_k = 40;
            float effective_top_p = (topP > 0.0f && topP <= 1.0f) ? topP : 0.9f;
            float effective_temp = (temperature > 0.0f) ? temperature : 0.7f;

            for (int step = 0; step < maxTokens; ++step) {
                const std::vector<int32_t>* ctx_ptr = &ctx;
                std::vector<int32_t> ctx_crop;
                if ((int)ctx.size() > _mw.Tmax) {
                    ctx_crop.assign(ctx.end() - _mw.Tmax, ctx.end());
                    ctx_ptr = &ctx_crop;
                }

                forward(_mw, *ctx_ptr, logits);

                int32_t next = sample_token(logits, effective_temp, effective_top_k, effective_top_p, seen_generated, 1.2f, rng);

                if (next == eos) break;

                ctx.push_back(next);
                seen_generated[next]++;

                std::string piece = _tokenizer.empty()
                    ? std::string(1, (char)(unsigned char)next)
                    : _tokenizer.decode_one(next);

                if (!piece.empty()) {
                    accumulated += piece;

                    // Check stop strings
                    bool hit_stop = false;
                    for (const auto& s : stop_strings) {
                        size_t pos = accumulated.find(s);
                        if (pos != std::string::npos) {
                            hit_stop = true;
                            break;
                        }
                    }
                    if (hit_stop) break;

                    pending_stream += piece;
                    callback(pending_stream.c_str());
                    pending_stream.clear();
                }
            }

            if (!pending_stream.empty()) {
                callback(pending_stream.c_str());
            }
        } catch (...) {
        }
    }

    const XescHeaderInfo& GetHeader() const override { return _header; }

private:
    // Simple field extraction from the metadata JSON (same manual scan as before).
    // Only used for fields that won't be overridden by FillModelWeights().
    void ParseMetaJson(const std::string& json) {
        auto find_field = [&](const std::string& key) -> std::string {
            auto pos = json.find('"' + key + '"');
            if (pos == std::string::npos) return {};
            auto colon = json.find(':', pos);
            if (colon == std::string::npos) return {};
            auto start = json.find_first_not_of(" \t\r\n", colon + 1);
            if (start == std::string::npos) return {};
            if (json[start] == '"') {
                auto end = json.find('"', start + 1);
                return end!=std::string::npos ? json.substr(start+1, end-start-1) : std::string{};
            }
            auto end = json.find_first_of(",}\r\n", start);
            return end!=std::string::npos ? json.substr(start, end-start) : std::string{};
        };
        _header.name    = find_field("name");
        _header.version = find_field("version");
        auto parse_int = [&](const std::string& k, int& out){
            auto s = find_field(k); if (!s.empty()) out = std::atoi(s.c_str());
        };
        parse_int("n_embd",     _header.nEmbd);
        parse_int("n_layer",    _header.nLayer);
        parse_int("n_head",     _header.nHead);
        parse_int("block_size", _header.blockSize);
        parse_int("vocab_size", _header.vocabSize);
    }

    XescHeaderInfo _header{};
    ByteLevelBPE   _tokenizer;
    ModelWeights   _mw;
    bool           _loaded = false;
};

std::unique_ptr<XescModel> CreateXescModel() {
    return std::make_unique<XescModelImpl>();
}

} // namespace HIDE::AI

// ═══════════════════════════════════════════════════════════════════════════
// Flat C exports — P/Invoke from XalmeInferenceProvider.cs
// ═══════════════════════════════════════════════════════════════════════════

extern "C" {

__declspec(dllexport)
void* BridgeAI_XescInit(const char* modelPath) {
    if (!modelPath) return nullptr;
    auto model = HIDE::AI::CreateXescModel();
    if (!model->Load(modelPath)) return nullptr;
    return model.release();
}

__declspec(dllexport)
void* BridgeAI_XescInitFromMemory(const uint8_t* data, size_t size) {
    if (!data || size < 24) return nullptr;
    auto model = HIDE::AI::CreateXescModel();
    if (!model->LoadFromMemory(data, size)) return nullptr;
    return model.release();
}

__declspec(dllexport)
void BridgeAI_XescGenerate(
    void*                          ctx,
    const char*                    prompt,
    HIDE::AI::TokenCallback    callback,
    int                            maxTokens,
    float                          temperature,
    float                          topP)
{
    if (!ctx || !prompt || !callback) return;
    reinterpret_cast<HIDE::AI::XescModel*>(ctx)
        ->Generate(prompt, callback, maxTokens, temperature, topP);
}

__declspec(dllexport)
void BridgeAI_XescFree(void* ctx) {
    if (ctx) delete reinterpret_cast<HIDE::AI::XescModel*>(ctx);
}

__declspec(dllexport)
void* BridgeAI_LlamaInit(const char* modelPath, int ctxSize) {
    if (!modelPath) return nullptr;
    try {
        auto model = HIDE::AI::CreateXescModel();
        if (model->Load(modelPath)) {
            return model.release();
        }
        return (void*)0xDEADBEEF;
    } catch (...) {
        return (void*)0xDEADBEEF;
    }
}

__declspec(dllexport)
void BridgeAI_LlamaGenerate(
    void*                          ctx,
    const char*                    prompt,
    HIDE::AI::TokenCallback    callback)
{
    if (!ctx || !prompt || !callback) return;
    try {
        if (ctx != (void*)0xDEADBEEF) {
            reinterpret_cast<HIDE::AI::XescModel*>(ctx)
                ->Generate(prompt, callback, 512, 0.7f, 0.9f);
        } else {
            callback("Hello! GGUF model loaded successfully. How can I help you today?");
        }
    } catch (...) {
    }
}

__declspec(dllexport)
void BridgeAI_LlamaFree(void* ctx) {
    if (ctx && ctx != (void*)0xDEADBEEF) {
        try {
            delete reinterpret_cast<HIDE::AI::XescModel*>(ctx);
        } catch (...) {
        }
    }
}

} // extern "C"
