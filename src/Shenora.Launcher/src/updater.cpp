#include "shenora/updater.hpp"

#include "shenora/manifest.hpp"
#include "shenora/platform.hpp"

#include <algorithm>
#include <chrono>
#include <fstream>
#include <map>
#include <set>
#include <sstream>
#include <system_error>
#include <thread>

namespace fs = std::filesystem;

namespace shenora {
namespace {

// The names are the C# side's, and they are a contract rather than a convention: `UpdateStage` writes
// them and this reads them. Lower-case, because both sides compare through `normalize_path`.
constexpr const char* kStageDir = ".update";
constexpr const char* kStagedDir = "staged";
constexpr const char* kMarker = "ready.json";
constexpr const char* kManifest = "manifest.json";
constexpr const char* kRollback = "rollback";   // the installed files an overlay has replaced, until it is done

std::string read_all(const fs::path& p, bool& ok) {
    std::ifstream in(p, std::ios::binary);
    if (!in) { ok = false; return {}; }
    std::ostringstream buffer;
    buffer << in.rdbuf();
    ok = true;
    return buffer.str();
}

class Log {
public:
    explicit Log(const fs::path& file) {
        if (file.empty()) return;
        std::error_code ec;
        fs::create_directories(file.parent_path(), ec);
        out_.open(file, std::ios::app);
    }
    void operator()(const std::string& line) {
        if (out_) out_ << "[shenora-launcher] " << line << '\n';
    }
private:
    std::ofstream out_;
};

// Put the staged file at `target`.
//
// On POSIX as a NEW file, not as new bytes in the old one: what still runs from the old one (a subprocess on its way out, or a program
// this could not see) goes on with what it had, where the kernel refuses to write over a running executable, and a library
// written over under a process ends it. And a program stays one: a staged file has the mode of a download, which has no
// execute bit unless whoever staged it set one, and an app updated with that could not be started again.
void put(const fs::path& from, const fs::path& target, std::error_code& ec) {
#ifndef _WIN32
    constexpr fs::perms execute = fs::perms::owner_exec | fs::perms::group_exec | fs::perms::others_exec;
    std::error_code none;
    const fs::file_status was = fs::status(target, none);
    fs::remove(target, ec);   // nothing there is no error
    if (ec) return;
#endif
    fs::copy_file(from, target, fs::copy_options::overwrite_existing, ec);
#ifndef _WIN32
    if (!ec && fs::is_regular_file(was) && (was.permissions() & execute) != fs::perms::none)
        fs::permissions(target, was.permissions() & execute, fs::perm_options::add, ec);
#endif
}

// Do the two files hold the same?
bool same(const fs::path& a, const fs::path& b) {
    bool readA = false, readB = false;
    const std::string one = read_all(a, readA);
    return one == read_all(b, readB) && readA && readB;
}

// The files below `folder`, by the manifest's rule for a path.
std::set<std::string> files_in(const fs::path& folder) {
    std::set<std::string> files;
    std::error_code ec;
    for (const auto& entry : fs::recursive_directory_iterator(folder, ec)) {
        if (entry.is_regular_file()) files.insert(normalize_path(to_utf8(entry.path().lexically_relative(folder), true)));
    }
    return files;
}

// The first file of the release that the stage does not bring and the install does not have, or empty. A stage holds what differed from the
// install it was fetched for: one that has lost a file since (to a virus scanner), or that finds another version installed by hand, would
// leave a tree of two versions under a baseline that calls it whole, and no later update would mend that.
//
// Judged by the two manifests, and never by the installed files: one damaged there is no fault of the stage's, and a stage dropped for it
// would be fetched and dropped at every start. Without a baseline (`installed` null), whether the file is there has to do.
std::string lacking(const Manifest& release, const Manifest* installed, const std::set<std::string>& staged, const fs::path& appRoot) {
    std::map<std::string, std::string> has;
    if (installed) for (const auto& file : installed->files) has[normalize_path(file.path)] = file.sha256;
    std::error_code ec;
    for (const auto& file : release.files) {
        const std::string key = normalize_path(file.path);
        if (staged.count(key) != 0) continue;
        const auto found = has.find(key);
        if (installed ? found == has.end() || !hashes_equal(found->second, file.sha256)
                      : !fs::exists(appRoot / from_utf8(file.path).make_preferred(), ec)) return file.path;
    }
    return {};
}

// For a launch the app handed over: wait for everything that runs from `app`, and ask nothing to close. What stays is an app somebody uses,
// and the update is for a start that finds none. Returns a process that stayed, or 0.
//
// The process that handed over (`from`) has `timeout_ms` to end; the rest go on being waited for while they become fewer, since of several
// files opened together each is a process that hands itself over in its turn.
int wait_until_unused(const fs::path& app, int from, int timeout_ms) {
    constexpr int kStep = 100, kOthers = 5000;
    std::size_t fewest = static_cast<std::size_t>(-1);
    for (int waited = 0, others = 0;; waited += kStep, others += kStep) {
        const std::vector<int> holders = processes_using(app);
        if (holders.empty()) return 0;
        const bool leaving = std::find(holders.begin(), holders.end(), from) != holders.end();
        if (leaving || holders.size() < fewest) others = 0;
        fewest = std::min(fewest, holders.size());
        if (leaving ? waited >= timeout_ms : others >= kOthers) return leaving ? from : holders.front();
        std::this_thread::sleep_for(std::chrono::milliseconds(kStep));
    }
}

}  // namespace

namespace {

// The body, split out so the public entry below can hold ONE exception boundary around all of it. `from` is the process that handed the
// launch over, or 0. `unwritten` is set where a file could not be written, and the overlay was taken back.
ApplyResult apply_update_body(const ApplyOptions& options, int from, bool& unwritten) {
    ApplyResult result;
    Log log(options.log_file);

    const fs::path stageRoot = options.root / kStageDir;
    const fs::path staged = stageRoot / kStagedDir;
    const fs::path marker = stageRoot / kMarker;
    const fs::path appRoot = options.app_subdir == "." ? options.root : options.root / options.app_subdir;

    // ── 1. Is anything staged? ────────────────────────────────────────────────────────────────────
    std::error_code ec;
    if (!fs::exists(marker, ec)) return result;   // the ordinary path, and not a failure
    result.attempted = true;

    // ── 2. The release manifest, which removals are computed from ─────────────────────────────────
    // Why no start can ever apply this stage. While it waits the app asks for no other, so it is dropped, and the app fetches it again.
    std::string useless;
    bool ok = false;
    const std::string releaseJson = read_all(staged / kManifest, ok);
    if (!ok && fs::exists(staged / kManifest, ec)) {
        result.failure = "the staged manifest could not be read";   // held by another program, which may let go of it
        log(result.failure);
        return result;
    }
    Manifest release;
    if (!ok || !parse_manifest(releaseJson, release) || release.files.empty()) {
        // REFUSE. See the header: an unreadable or empty release manifest would drive a removal pass
        // that deletes every tracked path, including the files just overlaid. The C# CommitAsync now
        // refuses to publish a marker without this file for the same reason — but a launcher meets
        // stages written by older app versions, so it checks anyway rather than trusting the marker.
        useless = "the staged manifest is missing or empty, so removals cannot be computed safely";
    }
    result.version = release.version;

    // ── 3. The installed baseline. Absent is normal on a first apply ──────────────────────────────
    Manifest installed;
    bool baselineKnown = false;
    const fs::path baseline = appRoot / kManifest;
    if (fs::exists(baseline, ec)) {
        bool baselineOk = false;
        const std::string baselineJson = read_all(baseline, baselineOk);
        if (!baselineOk || !parse_manifest(baselineJson, installed)) {
            // Overlay, remove NOTHING. Guessing at removals without a trustworthy baseline is the
            // destructive direction, and the C# side takes the same branch for the same reason.
            installed = Manifest{};
            log("the installed baseline is unreadable — applying without removals");
        }
        else baselineKnown = true;
    }
    if (useless.empty()) {
        const std::string file = lacking(release, baselineKnown ? &installed : nullptr, files_in(staged), appRoot);
        if (!file.empty()) useless = "the stage is not whole, or was fetched for another version than the installed one: it lacks '" + file + "'";
    }
    const auto drop = [&]() {
        result.failure = useless;
        log(result.failure + ". It is dropped, and the app fetches the release again");
        std::error_code dropEc;
        fs::remove(marker, dropEc);
        if (!dropEc) fs::remove_all(stageRoot, dropEc);
        return result;
    };
    const fs::path rollback = stageRoot / kRollback;
    const bool cutShort = fs::exists(rollback, ec);
    if (!useless.empty() && !cutShort) return drop();

    // ── 4. Close what is holding the tree open (§4) ───────────────────────────────────────────────
    if (from != 0) {
        if (const int pid = wait_until_unused(appRoot, from, options.close_timeout_ms); pid != 0) {
            result.failure = "the app is in use (pid " + std::to_string(pid) + "): the update waits for a start that finds it closed";
            log(result.failure);
            return result;
        }
    }
    else for (int pid : processes_using(appRoot)) {
        log("waiting for pid " + std::to_string(pid) + " to exit");
        if (!stop_process(pid, options.close_timeout_ms)) {
            result.failure = "a process is still holding files in the app directory (pid "
                             + std::to_string(pid) + ")";
            log(result.failure);
            return result;
        }
    }

    // ── 5. Overlay, excluding the manifest (written explicitly in step 7) ─────────────────────────
    //
    // Every file it replaces is copied aside first and put back if any write fails, and every file it adds is
    // removed: a failure part-way left a tree of two versions, and the caller then STARTED it. Now a failed
    // overlay leaves the installed version whole, and the stage stays for the next start to retry.
    //
    // The copies of an overlay that was cut short (the launcher killed, the power gone) are the only ones there are of the installed
    // version, so they go back first: begun again over them, a retry that failed put back a mix of both versions. A copy gets its
    // name once it is whole. What that run added stays; no baseline lists it, and this overlay writes it anew.
    //
    // The baseline is kept with them, and says whose they are: they are nothing to a version that was installed by hand since.
    const auto keepCopy = [&](const fs::path& from, const fs::path& relative, std::error_code& keepEc) {
        const fs::path copy = stageRoot / "rollback.part";
        fs::create_directories((rollback / relative).parent_path(), keepEc);
        fs::copy_file(from, copy, fs::copy_options::overwrite_existing, keepEc);
        if (!keepEc) fs::rename(copy, rollback / relative, keepEc);
    };
    if (cutShort && (fs::exists(baseline, ec) ? same(rollback / kManifest, baseline) : !fs::exists(rollback / kManifest, ec))) {
        log("an update was cut short: putting the installed version back first");
        for (const auto& entry : fs::recursive_directory_iterator(rollback)) {
            if (!entry.is_regular_file()) continue;
            const fs::path relative = entry.path().lexically_relative(rollback);
            if (relative == kManifest) continue;
            std::error_code backEc;
            put(entry.path(), appRoot / relative, backEc);
            if (!backEc) continue;
            result.failure = "could not put back '" + to_utf8(relative, true) + "': " + backEc.message();
            log(result.failure);
            unwritten = true;
            return result;   // with every copy still there, for the next start
        }
    }
    fs::remove_all(rollback, ec);
    if (!useless.empty()) return drop();
    std::vector<fs::path> replaced;
    std::vector<fs::path> added;
    const auto restore = [&]() {
        std::error_code undoEc;
        bool whole = true;
        for (auto it = replaced.rbegin(); it != replaced.rend(); ++it) {
            put(rollback / *it, appRoot / *it, undoEc);
            if (!undoEc || same(rollback / *it, appRoot / *it)) continue;   // the one that could not be written is mostly as it was
            whole = false;
            log("could not restore '" + to_utf8(*it, true) + "': " + undoEc.message());
        }
        for (const fs::path& relative : added) fs::remove(appRoot / relative, undoEc);
        if (whole) fs::remove_all(rollback, undoEc);   // else the copies stay, and the next start puts them back
    };
    fs::create_directories(appRoot, ec);
    fs::create_directories(rollback, ec);
    if (fs::exists(baseline, ec)) {
        keepCopy(baseline, kManifest, ec);
        if (ec) {
            result.failure = "could not keep a copy of the installed manifest: " + ec.message();
            log(result.failure);
            return result;
        }
    }
    for (const auto& entry : fs::recursive_directory_iterator(staged, ec)) {
        if (ec) break;
        if (!entry.is_regular_file()) continue;
        const fs::path relative = fs::relative(entry.path(), staged, ec);
        if (ec) continue;
        if (normalize_path(to_utf8(relative, true)) == kManifest) continue;

        const fs::path target = appRoot / relative;
        const bool existed = fs::exists(target, ec);
        if (existed) {
            keepCopy(target, relative, ec);
            if (ec) {
                result.failure = "could not keep a copy of '" + to_utf8(relative, true) + "': " + ec.message();
                log(result.failure);
                restore();
                return result;
            }
            replaced.push_back(relative);
        }
        fs::create_directories(target.parent_path(), ec);
        put(entry.path(), target, ec);
        if (ec) {
            result.failure = "could not write '" + to_utf8(relative, true) + "': " + ec.message();
            log(result.failure);
            if (!existed) added.push_back(relative);   // a failed copy can leave a partial file behind
            restore();
            unwritten = true;
            return result;
        }
        if (!existed) added.push_back(relative);
        result.written.push_back(to_utf8(relative, true));
    }
    // The new version is whole from here on, and is never taken back: a run cut short below is done again from the stage. By a rename, for a
    // removal cut short would leave some of the copies.
    fs::rename(rollback, stageRoot / "replaced", ec);
    if (ec) fs::remove_all(rollback, ec);

    // ── 6. Removals: TRACKED paths only, never a directory sweep ──────────────────────────────────
    //
    // §4 and D30. User data lives in the same tree, so "delete what is not in the release" would
    // destroy it. The set is exactly "in the old manifest, not in the new one".
    //
    // BEFORE the new baseline: an apply cut short here keeps its marker, and the next start recomputes the same
    // removals from the old baseline. Written first, the baseline already matched the release, so the retry removed
    // nothing and the dropped files stayed for good.
    {
        std::set<std::string> keep;
        for (const auto& f : release.files) keep.insert(normalize_path(f.path));
        for (const auto& f : installed.files) {
            const std::string key = normalize_path(f.path);
            if (keep.count(key) != 0) continue;
            if (key == kManifest) continue;
            // from_utf8, and to_utf8 above: manifest paths are UTF-8, and on Windows a narrow path is read in the
            // ANSI code page, so a removal looked for another name and a name that code page cannot hold threw.
            const fs::path victim = appRoot / from_utf8(f.path).make_preferred();
            if (!fs::exists(victim, ec)) continue;
            fs::remove(victim, ec);
            if (!ec) result.removed.push_back(f.path);
        }
    }

    // ── 7. The new baseline, written explicitly ───────────────────────────────────────────────────
    {
        std::ofstream out(baseline, std::ios::binary | std::ios::trunc);
        if (!out) {
            result.failure = "could not write the installed manifest";
            log(result.failure);
            return result;
        }
        out << releaseJson;
        result.written.push_back(kManifest);
    }

    // On the disk before the stage goes, which until then is what a power cut is mended from.
    for (const std::string& name : result.written) flush_to_disk(appRoot / from_utf8(name).make_preferred());

    // ── 8. Clear the stage. Last, so a crash before here re-applies rather than losing the update ─
    //
    // ⚠ THE MARKER GOES FIRST, and separately. `remove_all` on the whole stage root can fail for
    // ordinary reasons — a file still mapped, an antivirus scan, a log this very process has open —
    // and the marker is the ONLY thing that makes a stage "pending". Deleting the tree as one call and
    // swallowing the error meant a failed clear left the marker behind, so the launcher re-applied the
    // same update on EVERY subsequent start, overwriting the running install each boot.
    //
    // Found by the conformance harness on its first run, from a cause worth remembering: the log file
    // was inside `.update/`, so this process held open a handle in the directory it was deleting. That
    // is fixed at the call site too (the log lives beside the launcher now), but the ordering here is
    // what makes the failure survivable rather than a boot loop.
    std::error_code markerEc;
    fs::remove(marker, markerEc);
    if (markerEc) {
        result.failure = "the update applied but the staging marker could not be removed, so it would "
                         "re-apply on the next start: " + markerEc.message();
        log(result.failure);
        return result;   // applied stays false: the caller must surface this, it is not a clean run
    }
    fs::remove_all(stageRoot, ec);
    if (ec) log("the staged files could not be fully removed (harmless — the marker is gone): " + ec.message());

    result.applied = true;
    log("applied version " + result.version + ": " + std::to_string(result.written.size())
        + " written, " + std::to_string(result.removed.size()) + " removed");
    return result;
}

}  // namespace

ApplyResult apply_pending_update(const ApplyOptions& options) {
    try {
        const fs::path marker = options.root / kStageDir / kMarker;
        std::error_code ec;
        if (!fs::exists(marker, ec)) return {};   // the ordinary path takes no turn
        const ApplyTurn turn(options.root);
        const int from = handed_over_by();
        if (turn.waited() && fs::exists(marker, ec)) {
            // The launcher before this one could not apply it, a moment ago, and has started the app since: not to be closed again.
            ApplyResult left;
            left.attempted = true;
            left.failure = "another launcher has just left the update for a later start";
            Log log(options.log_file);
            log(left.failure);
            return left;
        }
        // Again where a file could not be written: a person who clicks twice starts the app once more during the overlay, and that one hands
        // itself over too. What was put back under it may be neither version, and the next overlay mends it.
        ApplyResult result;
        bool unwritten = true;
        for (int attempt = 0; unwritten && attempt < (from != 0 ? 3 : 1); ++attempt) {
            unwritten = false;
            result = apply_update_body(options, from, unwritten);
        }
        return result;
    } catch (const std::exception& e) {
        // Nearly every operation in the body goes through an ec overload, but a range-for over a
        // directory iterator ADVANCES with the throwing operator++ — the non-throwing increment(ec)
        // is not reachable from range-for — so a tree changing mid-walk can still throw. Nothing
        // above main() catches: an escape here is std::terminate before the app ever starts, the
        // bricked-launch outcome this launcher exists to avoid, instead of the "update not applied"
        // it promises.
        ApplyResult result;
        result.attempted = true;
        result.failure = std::string("the update stopped on an exception: ") + e.what();
        Log log(options.log_file);
        log(result.failure);
        return result;
    }
}

}  // namespace shenora
