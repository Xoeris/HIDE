#!/usr/bin/env python3
"""Generates the per-language string files (Languages/<code>.json) from the English master (Languages/en.json).

Order of lookup for every key and language:
  1. Languages/extra/<code>.json   hand-written or previously machine-translated strings (kept between runs)
  2. the built-in CORE table below (language picker, Settings / About titles)
  3. English (the app falls back to English for anything missing anyway)

Usage:
  py -3 gen_languages.py                      write every Languages/<code>.json
  py -3 gen_languages.py --translate URL      first fill the missing strings through a LibreTranslate-compatible
                                              server (add --key KEY if it needs one) and cache them in Languages/extra/
Run it from the folder that contains Languages/, or pass --dir.
"""
import argparse, json, sys, urllib.request
from pathlib import Path

# code, name written in that language (shown in the picker)
LANGS = [
    ("en", "English"), ("id", "Bahasa Indonesia"), ("es", "Español"), ("pt", "Português"), ("fr", "Français"),
    ("de", "Deutsch"), ("it", "Italiano"), ("nl", "Nederlands"), ("pl", "Polski"), ("ru", "Русский"),
    ("uk", "Українська"), ("tr", "Türkçe"), ("ar", "العربية"), ("hi", "हिन्दी"), ("bn", "বাংলা"),
    ("zh", "简体中文"), ("ja", "日本語"), ("ko", "한국어"), ("vi", "Tiếng Việt"), ("th", "ไทย"),
    ("ms", "Bahasa Melayu"), ("fa", "فارسی"), ("he", "עברית"), ("sv", "Svenska"), ("cs", "Čeština"), ("ro", "Română"),
]

_T = {  # code: (settings, about, language, language description)
    "en": ("Settings", "About", "Language", "Choose the language of the interface. Text that is not translated yet stays in English."),
    "id": ("Pengaturan", "Tentang", "Bahasa", "Pilih bahasa antarmuka. Teks yang belum diterjemahkan tetap dalam bahasa Inggris."),
    "es": ("Ajustes", "Acerca de", "Idioma", "Elige el idioma de la interfaz. El texto que aún no está traducido permanece en inglés."),
    "pt": ("Configurações", "Sobre", "Idioma", "Escolha o idioma da interface. O texto ainda não traduzido permanece em inglês."),
    "fr": ("Paramètres", "À propos", "Langue", "Choisissez la langue de l'interface. Le texte non encore traduit reste en anglais."),
    "de": ("Einstellungen", "Über", "Sprache", "Wählen Sie die Sprache der Oberfläche. Noch nicht übersetzter Text bleibt Englisch."),
    "it": ("Impostazioni", "Informazioni", "Lingua", "Scegli la lingua dell'interfaccia. Il testo non ancora tradotto resta in inglese."),
    "nl": ("Instellingen", "Over", "Taal", "Kies de taal van de interface. Tekst die nog niet is vertaald blijft in het Engels."),
    "pl": ("Ustawienia", "O programie", "Język", "Wybierz język interfejsu. Tekst, który nie został jeszcze przetłumaczony, pozostaje po angielsku."),
    "ru": ("Настройки", "О программе", "Язык", "Выберите язык интерфейса. Непереведённый текст остаётся на английском."),
    "uk": ("Налаштування", "Про програму", "Мова", "Виберіть мову інтерфейсу. Неперекладений текст залишається англійською."),
    "tr": ("Ayarlar", "Hakkında", "Dil", "Arayüz dilini seçin. Henüz çevrilmemiş metinler İngilizce kalır."),
    "ar": ("الإعدادات", "حول", "اللغة", "اختر لغة الواجهة. يبقى النص غير المترجم بالإنجليزية."),
    "hi": ("सेटिंग्स", "के बारे में", "भाषा", "इंटरफ़ेस की भाषा चुनें। जो टेक्स्ट अभी अनुवादित नहीं है वह अंग्रेज़ी में रहेगा।"),
    "bn": ("সেটিংস", "সম্পর্কে", "ভাষা", "ইন্টারফেসের ভাষা বেছে নিন। যে লেখা এখনো অনুবাদ হয়নি তা ইংরেজিতেই থাকবে।"),
    "zh": ("设置", "关于", "语言", "选择界面语言。尚未翻译的文字将保持英文。"),
    "ja": ("設定", "バージョン情報", "言語", "インターフェースの言語を選択します。未翻訳のテキストは英語のままです。"),
    "ko": ("설정", "정보", "언어", "인터페이스 언어를 선택하세요. 아직 번역되지 않은 텍스트는 영어로 유지됩니다."),
    "vi": ("Cài đặt", "Giới thiệu", "Ngôn ngữ", "Chọn ngôn ngữ giao diện. Văn bản chưa được dịch vẫn giữ tiếng Anh."),
    "th": ("การตั้งค่า", "เกี่ยวกับ", "ภาษา", "เลือกภาษาของอินเทอร์เฟซ ข้อความที่ยังไม่ได้แปลจะยังคงเป็นภาษาอังกฤษ"),
    "ms": ("Tetapan", "Perihal", "Bahasa", "Pilih bahasa antara muka. Teks yang belum diterjemahkan kekal dalam bahasa Inggeris."),
    "fa": ("تنظیمات", "درباره", "زبان", "زبان رابط کاربری را انتخاب کنید. متن‌هایی که هنوز ترجمه نشده‌اند به انگلیسی باقی می‌مانند."),
    "he": ("הגדרות", "אודות", "שפה", "בחר את שפת הממשק. טקסט שעדיין לא תורגם יישאר באנגלית."),
    "sv": ("Inställningar", "Om", "Språk", "Välj gränssnittets språk. Text som ännu inte är översatt förblir på engelska."),
    "cs": ("Nastavení", "O aplikaci", "Jazyk", "Vyberte jazyk rozhraní. Dosud nepřeložený text zůstává v angličtině."),
    "ro": ("Setări", "Despre", "Limbă", "Alege limba interfeței. Textul care nu este încă tradus rămâne în engleză."),
}
CORE_KEYS = ("settings.title", "about.title", "language.title", "language.desc")
CORE = {code: dict(zip(CORE_KEYS, vals)) for code, vals in _T.items()}


def load(path):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except FileNotFoundError:
        return {}


def machine_translate(url, key, text, target):
    body = {"q": text, "source": "en", "target": "zh-Hans" if target == "zh" else target, "format": "text"}
    if key:
        body["api_key"] = key
    req = urllib.request.Request(url.rstrip("/") + "/translate", json.dumps(body).encode("utf-8"),
                                 {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=30) as r:
        return json.loads(r.read().decode("utf-8"))["translatedText"]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dir", default="Languages")
    ap.add_argument("--translate", metavar="URL", help="LibreTranslate-compatible server used for strings that have no translation yet")
    ap.add_argument("--key")
    a = ap.parse_args()
    root = Path(a.dir)
    en = load(root / "en.json")
    for k in CORE_KEYS:
        en.setdefault(k, CORE["en"][k])
    (root / "extra").mkdir(parents=True, exist_ok=True)
    (root / "en.json").write_text(json.dumps(en, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    missing_total = 0
    for code, _name in LANGS:
        if code == "en":
            continue
        extra_path = root / "extra" / f"{code}.json"
        extra = load(extra_path)
        out, missing = {}, 0
        for k, english in en.items():
            if k in extra:
                out[k] = extra[k]
            elif k in CORE.get(code, {}):
                out[k] = CORE[code][k]
            elif a.translate:
                try:
                    out[k] = extra[k] = machine_translate(a.translate, a.key, english, code)
                except Exception as ex:
                    print(f"  {code}: {k}: {ex}", file=sys.stderr)
                    out[k] = english
                    missing += 1
            else:
                out[k] = english
                missing += 1
        if a.translate and extra:
            extra_path.write_text(json.dumps(extra, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        (root / f"{code}.json").write_text(json.dumps(out, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        missing_total += missing
        print(f"{code}: {len(out) - missing}/{len(out)} translated")
    (root / "languages.json").write_text(json.dumps([{"code": c, "name": n} for c, n in LANGS], ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"{len(LANGS)} languages, {missing_total} strings still in English")


if __name__ == "__main__":
    main()
