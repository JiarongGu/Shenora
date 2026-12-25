// Which app a launcher starts, and whether that app needs a .NET of the machine's. Both are read from the installed folder and neither
// is compiled in, so the stock binary serves an app of any name, with or without a .NET of its own, and nobody builds a launcher for that.
#pragma once

#include <filesystem>
#include <string>

namespace shenora {

/// The app a launcher at `self` starts, in `folder`: the one that has the launcher's own file name (`Notes.exe` starts `app/Notes.exe`),
/// else `fallback`, which need not be there.
std::filesystem::path installed_app(const std::filesystem::path& self, const std::filesystem::path& folder, const std::string& fallback);

/// Does the app at `app` run on the machine's .NET? No for one published with a .NET of its own, and no where nothing says so (one
/// published as a single file, or no .NET app at all): its own host says what it lacks, and an app refused here for nothing never starts.
bool needs_installed_dotnet(const std::filesystem::path& app);

}  // namespace shenora
