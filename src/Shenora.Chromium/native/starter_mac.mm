// The Chromium shell's macOS starter: the executable a macOS app's startup screen needs in front of it (D103).
//
// The browser process on macOS IS the .NET apphost, so nothing native of the kit's runs first; with ShenoraChromiumStartupScreen the
// build lays this one binary out twice in the bundle, and the name it runs under says which half it is:
//   <App>.app/Contents/MacOS/<App>                                            the starter, the bundle's executable
//   <App>.app/Contents/Frameworks/<App> Startup Screen.app/Contents/MacOS/…   the screen, a background app (LSUIElement) of its own
// The starter spawns the screen and then BECOMES the app (<App>.App beside it) with exec. That is the other way round from Linux, where
// the starter stays the parent: LaunchServices tracks the process it launched, and the Dock's icon, activation and the Apple events that
// open documents and URLs all go to that pid, so the app has to be it. exec keeps the pid; the app's status and signals are then its own.
//
// The app is passed --startup-screen <pid of the screen>, and closes it with SIGTERM at its first window. The screen is the app's child
// (exec keeps children too), so the app can tell a live screen from a reused pid. It ends by itself at its timeout, or with the app.
//
// The screen's description and picture are files in ITS bundle's Resources, never bytes on the end of an executable as on Linux: a
// Mach-O with anything after its last segment cannot be signed, and a bundle's signature seals its Resources.
//
//   node devtools/dev.mjs cef-native --rid osx-arm64      (on a Mac) builds it with clang
#import <Foundation/Foundation.h>

#include <limits.h>
#include <mach-o/dyld.h>
#include <signal.h>
#include <spawn.h>
#include <stdlib.h>
#include <unistd.h>

#include <cerrno>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <vector>

#include "screen_description.hpp"

extern char** environ;

namespace {

constexpr char kFlag[] = "--startup-screen";
constexpr char kScreenSuffix[] = " Startup Screen";   // the build's name for the screen's bundle and executable
constexpr char kDescription[] = "startup-screen.txt";
constexpr char kPicture[] = "startup-screen.png";

std::string self_path() {
  char raw[PATH_MAX];
  uint32_t size = sizeof raw;
  if (_NSGetExecutablePath(raw, &size) != 0) return std::string();
  char real[PATH_MAX];
  return realpath(raw, real) ? std::string(real) : std::string(raw);
}

bool ends_with(const std::string& text, const std::string& end) {
  return text.size() > end.size() && text.compare(text.size() - end.size(), end.size(), end) == 0;
}

bool has_flag(int argc, char** argv) {
  for (int i = 1; i < argc; ++i)
    if (strcmp(argv[i], kFlag) == 0 || strncmp(argv[i], "--startup-screen=", 17) == 0) return true;
  return false;
}

// The screen's half. `app` is the pid that spawned it, the app's own: another parent means the app has ended.
int run_screen(const std::string& dir, pid_t app) {
  @autoreleasepool {
    const std::string resources = dir + "/../Resources/";
    NSString* folder = [NSString stringWithUTF8String:resources.c_str()];
    NSData* text = [NSData dataWithContentsOfFile:[folder stringByAppendingString:@(kDescription)]];
    NSData* png = [NSData dataWithContentsOfFile:[folder stringByAppendingString:@(kPicture)]];
    shenora::StartupScreenDescription description;
    if (!text || !png
        || !shenora_chromium::parse_screen_description(std::string(static_cast<const char*>(text.bytes), text.length), description)) {
      fprintf(stderr, "shenora starter: no startup screen: its description or picture is missing from %s\n", resources.c_str());
      return 1;
    }
    description.png = static_cast<const unsigned char*>(png.bytes);
    description.png_size = png.length;
    std::string error;
    const std::unique_ptr<shenora::StartupScreen> screen = shenora::StartupScreen::show(description, error);
    if (!screen) {
      fprintf(stderr, "shenora starter: no startup screen: %s\n", error.c_str());
      return 1;
    }
    screen->pump_until([app] { return getppid() != app; }, description.timeout_ms);
  }
  return 0;
}

// The screen's process, or 0 when there is none to start: no screen in the bundle, or it would not spawn.
pid_t spawn_screen(const std::string& dir, const std::string& name) {
  const std::string screen = name + kScreenSuffix;
  const std::string path = dir + "/../Frameworks/" + screen + ".app/Contents/MacOS/" + screen;
  if (access(path.c_str(), X_OK) != 0) return 0;
  std::string parent = std::to_string(getpid());
  std::string first = path;
  char* const arguments[] = {&first[0], &parent[0], nullptr};
  pid_t child = 0;
  const int error = posix_spawn(&child, path.c_str(), nullptr, nullptr, arguments, environ);
  if (error != 0) {
    fprintf(stderr, "shenora starter: no startup screen: %s: %s\n", path.c_str(), strerror(error));
    return 0;
  }
  return child;
}

}  // namespace

int main(int argc, char** argv) {
  const std::string self = self_path();
  const size_t slash = self.find_last_of('/');
  const std::string dir = slash == std::string::npos ? "." : self.substr(0, slash);
  const std::string name = slash == std::string::npos ? self : self.substr(slash + 1);

  if (ends_with(name, kScreenSuffix)) {
    const long app = argc > 1 ? strtol(argv[1], nullptr, 10) : 0;
    return app > 1 ? run_screen(dir, static_cast<pid_t>(app)) : 1;   // opened by hand: no app to show it for
  }

  const std::string app = dir + "/" + name + ".App";
  if (access(app.c_str(), X_OK) != 0) {
    fprintf(stderr, "shenora starter: the app is not beside %s (%s.App)\n", self.c_str(), name.c_str());
    return 127;
  }
  // With the flag already given, the update launcher's screen is the one up.
  const pid_t screen = has_flag(argc, argv) ? 0 : spawn_screen(dir, name);

  std::vector<std::string> arguments{self};
  if (screen > 0) {
    arguments.push_back(kFlag);
    arguments.push_back(std::to_string(screen));
  }
  for (int i = 1; i < argc; ++i) arguments.push_back(argv[i]);
  std::vector<char*> exec_argv;
  for (std::string& argument : arguments) exec_argv.push_back(&argument[0]);
  exec_argv.push_back(nullptr);
  execv(app.c_str(), exec_argv.data());
  fprintf(stderr, "shenora starter: %s: %s\n", app.c_str(), strerror(errno));
  if (screen > 0) kill(screen, SIGTERM);
  return 127;
}
