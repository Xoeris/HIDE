// nlohmann_json.h — wrapper that disables the ABI-versioned inline namespace
// before including json.hpp.
//
// Background:
//   nlohmann/json 3.11.x wraps all its types in an "inline namespace json_abi_vX_Y_Z"
//   (or "json_abi") inside "namespace nlohmann". The user-defined literal operators
//   (operator ""_json) at the bottom of the header reference "nlohmann::json" by the
//   fully-qualified outer name while still inside the versioned inner namespace.
//   MSVC's name lookup resolves "json" as ambiguous between the type and the inner
//   namespace alias at that point, causing C2872. Defining NLOHMANN_JSON_NAMESPACE_BEGIN
//   / NLOHMANN_JSON_NAMESPACE_END to simple non-versioned wrappers avoids the issue.
//
#pragma once
#ifndef HIDE_NLOHMANN_JSON_WRAPPER_H
#define HIDE_NLOHMANN_JSON_WRAPPER_H

// Disable ABI versioning — forces type name to be simply "nlohmann::json"
#define NLOHMANN_JSON_NAMESPACE_BEGIN  namespace nlohmann {
#define NLOHMANN_JSON_NAMESPACE_END    }

#include "nlohmann/json.hpp"

#endif // HIDE_NLOHMANN_JSON_WRAPPER_H
