#pragma once

#include <string>
#include <vector>
#include <memory>
#include <functional>

namespace HIDE::AI {

typedef void (*TokenCallback)(const char* token);

struct XescHeaderInfo {
    uint32_t formatVersion = 0;
    std::string name;
    std::string version;
    int blockSize = 512;
    int vocabSize = 32000;
    int nLayer = 6;
    int nHead = 6;
    int nEmbd = 384;
};

class XescModel {
public:
    virtual ~XescModel() = default;
    virtual bool Load(const std::string& path) = 0;
    virtual bool LoadFromMemory(const uint8_t* data, size_t size) = 0;
    virtual void Generate(const std::string& prompt, TokenCallback callback, int maxTokens, float temperature, float topP) = 0;
    virtual const XescHeaderInfo& GetHeader() const = 0;
};

std::unique_ptr<XescModel> CreateXescModel();

} // namespace HIDE::AI
