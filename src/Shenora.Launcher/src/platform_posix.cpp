#include "shenora/platform.hpp"

#ifndef _WIN32

// ⚠ INCLUDE WHAT YOU USE — MSVC does not make you, and gcc does. This file compiled clean on Windows
// (where <thread> and friends drag in most of the standard library through their own headers) and failed
// on the first Linux build with "'all_of' is not a member of 'std'". <algorithm> and <chrono> are both
// used below and neither was included; the Windows build had been hiding it.
#include <algorithm>
#include <cerrno>
#include <chrono>
#include <csignal>
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <iterator>
#include <system_error>
#include <thread>

#include <fcntl.h>
#include <unistd.h>
#include <sys/file.h>
#include <sys/types.h>
#include <sys/wait.h>

namespace fs = std::filesystem;

namespace shenora {
namespace {

// A process that has ended and waits for its parent to collect it still answers kill(), and one whose parent never does (started by a
// script that then became the window manager, or in a container with no init) was waited for, killed, and called a process still
// holding the app's files. Linux's /proc says it: "pid (name) state …", and the name may hold anything, a bracket too.
bool still_running(int pid) {
    if (kill(pid, 0) != 0) return false;
    std::ifstream in("/proc/" + std::to_string(pid) + "/stat", std::ios::binary);
    const std::string stat((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    const std::size_t name_end = stat.rfind(')');
    if (name_end == std::string::npos || name_end + 2 >= stat.size()) return true;
    return stat[name_end + 2] != 'Z' && stat[name_end + 2] != 'X';
}

// The child's side of a start: become the app, or say why not on `report` and end.
[[noreturn]] void become(const fs::path& exe, const std::vector<std::string>& args, int report) {
    setsid();
    std::vector<char*> argv;
    std::string exeStr = exe.string();
    argv.push_back(exeStr.data());
    std::vector<std::string> owned(args);
    for (auto& a : owned) argv.push_back(a.data());
    argv.push_back(nullptr);
    std::error_code ec;
    fs::current_path(exe.parent_path(), ec);
    execv(exeStr.c_str(), argv.data());
    const int why = errno;
    const ssize_t told = write(report, &why, sizeof why);
    _exit(told == sizeof why ? 127 : 126);
}

// A pipe whose writing end an exec closes: nothing to read means the app runs, an errno why it does not. A start that failed was
// taken for one that worked, so an app that had lost its execute permission did not open and nothing said so.
struct StartReport {
    int ends[2] = {-1, -1};
    bool open() {
        if (pipe(ends) != 0) return false;
        fcntl(ends[0], F_SETFD, FD_CLOEXEC);
        fcntl(ends[1], F_SETFD, FD_CLOEXEC);
        return true;
    }
    // The parent's side: true when the app runs; else errno is why.
    bool started() {
        close(ends[1]);
        int why = 0;
        ssize_t got;
        do got = read(ends[0], &why, sizeof why); while (got < 0 && errno == EINTR);
        close(ends[0]);
        if (got != static_cast<ssize_t>(sizeof why)) return true;
        errno = why;
        return false;
    }
    void drop() { close(ends[0]); close(ends[1]); }
};

// Is there a shared framework of at least `major` under this .NET folder?
bool framework_under(const fs::path& root, int major) {
    std::error_code ec;
    for (const auto& entry : fs::directory_iterator(root / "shared" / "Microsoft.NETCore.App", ec)) {
        std::error_code entryEc;
        if (entry.is_directory(entryEc) && std::atoi(entry.path().filename().string().c_str()) >= major) return true;
    }
    return false;
}

}  // namespace

fs::path executable_path() {
    std::error_code ec;
    // /proc/self/exe is Linux's answer and is exact — it survives a rename and a relative invocation,
    // neither of which argv[0] does.
    fs::path p = fs::read_symlink("/proc/self/exe", ec);
    return ec ? fs::path{} : p;
}

std::vector<int> processes_using(const fs::path& root) {
    std::vector<int> holders;
    const pid_t self = getpid();
    std::error_code ec;
    std::string prefix = fs::absolute(root, ec).lexically_normal().string();
    if (ec) return holders;
    // Ending in a separator, so `…/app` does not also claim `…/app-old/…`: a bare prefix closed, then killed, a
    // process that only shared the start of the name.
    while (!prefix.empty() && prefix.back() == '/') prefix.pop_back();
    prefix.push_back('/');

    // Walk /proc rather than shelling out to lsof: no dependency, no PATH assumption, and it works in
    // the minimal container an update might run in. A process we cannot read is skipped, which keeps
    // the "empty means cannot tell" contract honest.
    for (const auto& entry : fs::directory_iterator("/proc", ec)) {
        if (ec) break;
        const std::string name = entry.path().filename().string();
        if (name.empty() || !std::all_of(name.begin(), name.end(), [](char c) { return c >= '0' && c <= '9'; }))
            continue;
        const int pid = std::atoi(name.c_str());
        if (pid == self) continue;

        std::error_code linkEc;
        const fs::path exe = fs::read_symlink(entry.path() / "exe", linkEc);
        if (linkEc) continue;
        const std::string image = exe.string();
        if (image.size() > prefix.size() && image.compare(0, prefix.size(), prefix) == 0) {
            holders.push_back(pid);
        }
    }
    return holders;
}

bool stop_process(int pid, int timeout_ms) {
    // SIGTERM first — the app gets to release its own locks. SIGKILL only after the wait, for the same
    // reason the Windows path posts WM_CLOSE before terminating.
    if (kill(pid, SIGTERM) != 0) return true;   // already gone, or not ours

    const int step = 50;
    for (int waited = 0; waited < timeout_ms; waited += step) {
        if (!still_running(pid)) return true;
        std::this_thread::sleep_for(std::chrono::milliseconds(step));
    }
    kill(pid, SIGKILL);
    for (int waited = 0; waited < 2000; waited += step) {
        if (!still_running(pid)) return true;
        std::this_thread::sleep_for(std::chrono::milliseconds(step));
    }
    return false;
}

int handed_over_by() {
    const char* value = std::getenv(kHandover);
    return value ? std::atoi(value) : 0;   // up to the '|'
}

// On the folder itself, so that no lock file is left in it. The app does not hold it: it is let go before the app is started, and CLOEXEC.
void flush_to_disk(const fs::path& file) {
    const int handle = ::open(file.c_str(), O_RDONLY | O_CLOEXEC);
    if (handle < 0) return;
    ::fsync(handle);
    ::close(handle);
}

ApplyTurn::ApplyTurn(const fs::path& root) {
    const int folder = open(root.c_str(), O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (folder < 0) return;
    int got = flock(folder, LOCK_EX | LOCK_NB);
    if (got != 0 && errno == EWOULDBLOCK) {
        waited_ = true;
        do got = flock(folder, LOCK_EX); while (got != 0 && errno == EINTR);
    }
    if (got != 0) { close(folder); return; }
    folder_ = folder;
}

ApplyTurn::~ApplyTurn() {
    if (folder_ >= 0) close(folder_);
}

bool start_detached(const fs::path& exe, const std::vector<std::string>& args) {
    StartReport report;
    if (!report.open()) return false;
    const pid_t first = fork();
    if (first < 0) { report.drop(); return false; }
    if (first > 0) {
        // Reap the intermediate immediately. Double-fork so the app is re-parented to init and does
        // not become a zombie when this launcher exits moments later.
        int status = 0;
        waitpid(first, &status, 0);
        return report.started();
    }

    const pid_t second = fork();
    if (second < 0) {
        const int why = errno;
        _exit(write(report.ends[1], &why, sizeof why) == sizeof why ? 127 : 126);
    }
    if (second > 0) _exit(0);   // intermediate child leaves at once
    become(exe, args, report.ends[1]);
}

bool start_watched(const fs::path& exe, const std::vector<std::string>& args, StartedProcess& out) {
    // One fork, not start_detached's two: the launcher waits for the app, so it must know its pid. If the launcher
    // exits first, init adopts and reaps the app.
    StartReport report;
    if (!report.open()) return false;
    const pid_t child = fork();
    if (child < 0) { report.drop(); return false; }
    if (child == 0) become(exe, args, report.ends[1]);
    if (!report.started()) {
        const int why = errno;
        int status = 0;
        waitpid(child, &status, 0);
        errno = why;
        return false;
    }
    out.pid = static_cast<int>(child);
    return true;
}

bool has_exited(StartedProcess& process) {
    if (process.pid <= 0) return true;
    int status = 0;
    const pid_t r = waitpid(process.pid, &status, WNOHANG);
    if (r == 0) return false;
    process.pid = 0;   // reaped, or not ours any more
    return true;
}

void release_process(StartedProcess& process) { process.pid = 0; }

void show_error(const std::string& title, const std::string& message) {
    std::fprintf(stderr, "%s: %s\n", title.c_str(), message.c_str());
}

void stdout_to_parent_console() {}   // a POSIX program's stdout is its terminal already

bool dotnet_runtime_present(int major) {
    // The shared framework directory is what the installer lays down; checking for a versioned subdirectory is cheaper and more
    // reliable than parsing `dotnet --list-runtimes`, which needs `dotnet` on PATH in the first place. Every place the app's own
    // host may look, for a runtime missed here keeps an app that would run from being started: the environment, the file where a
    // distribution registers its own (Fedora's is /usr/lib64/dotnet), and the defaults.
    std::vector<fs::path> roots;
    for (const char* name : { "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "DOTNET_ROOT" })
        if (const char* home = std::getenv(name); home && *home) roots.emplace_back(home);
    for (const char* file : { "/etc/dotnet/install_location_x64", "/etc/dotnet/install_location_arm64", "/etc/dotnet/install_location" }) {
        std::ifstream in(file);
        std::string line;
        if (std::getline(in, line) && !line.empty()) roots.emplace_back(line);
    }
    for (const char* usual : { "/usr/share/dotnet", "/usr/lib/dotnet", "/usr/lib64/dotnet" }) roots.emplace_back(usual);
    return std::any_of(roots.begin(), roots.end(), [major](const fs::path& root) { return framework_under(root, major); });
}

// The native narrow encoding here, which is UTF-8 on every system this library targets.
std::vector<std::string> utf8_arguments(int argc, char** argv) {
    return argc > 1 ? std::vector<std::string>(argv + 1, argv + argc) : std::vector<std::string>{};
}

}  // namespace shenora

#endif  // !_WIN32
