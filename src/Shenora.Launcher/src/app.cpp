#include "shenora/app.hpp"

#include "shenora/platform.hpp"

#include <system_error>

namespace fs = std::filesystem;

namespace shenora {
namespace {

#if defined(_WIN32)
constexpr const char* kHostPolicy = "hostpolicy.dll";
#elif defined(__APPLE__)
constexpr const char* kHostPolicy = "libhostpolicy.dylib";
#else
constexpr const char* kHostPolicy = "libhostpolicy.so";
#endif

bool ends_with(const std::string& text, const std::string& end) {
    return text.size() >= end.size() && text.compare(text.size() - end.size(), end.size(), end) == 0;
}

/// Is a .NET app's configuration in `folder`?
bool has_runtime_config(const fs::path& folder) {
    std::error_code ec;
    for (fs::directory_iterator at(folder, ec), end; !ec && at != end; at.increment(ec))
        if (ends_with(to_utf8(at->path().filename()), ".runtimeconfig.json")) return true;
    return false;
}

}  // namespace

fs::path installed_app(const fs::path& self, const fs::path& folder, const std::string& fallback) {
    const fs::path named = folder / self.filename();
    std::error_code ec;
    // Never itself, where the app lies beside the launcher (`kAppSubdir` as "."): it would start itself for ever.
    if (fs::is_regular_file(named, ec) && !fs::equivalent(named, self, ec)) return named;
    return folder / from_utf8(fallback);
}

bool needs_installed_dotnet(const fs::path& app) {
    // Beside the app, or in lib/, where a Chromium app published into folders has its .NET side (D96). A .NET the app brings lies beside
    // its configuration, and the policy library is the part every such app has.
    for (const fs::path& folder : { app.parent_path(), app.parent_path() / "lib" }) {
        if (!has_runtime_config(folder)) continue;
        std::error_code ec;
        return !fs::exists(folder / kHostPolicy, ec);
    }
    return false;
}

}  // namespace shenora
