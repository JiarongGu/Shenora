// The startup screen on macOS (D103): a borderless, non-activating AppKit panel holding the update launcher's own pixels
// (startup_screen_compose.cpp). It runs in a process of its own (starter_mac.mm), so AppKit aborting for want of a window server ends
// the screen and never the app, and the app's process reaches LaunchServices having touched no AppKit before .NET.
#import <AppKit/AppKit.h>
#import <QuartzCore/QuartzCore.h>

#include <unistd.h>

#include <algorithm>
#include <chrono>
#include <cmath>

#include "shenora/startup_screen.hpp"

namespace shenora {
namespace {

// Rows [from, from + rows) of a frame as an image. The pixels are 0xAARRGGBB words, premultiplied: BGRA in memory on every Mac.
CGImageRef create_image(const ScreenPixels& frame, int from, int rows) {
  const size_t stride = static_cast<size_t>(frame.width) * 4;
  CFDataRef bytes = CFDataCreate(kCFAllocatorDefault,
                                 reinterpret_cast<const UInt8*>(frame.bgra.data()) + stride * static_cast<size_t>(from),
                                 static_cast<CFIndex>(stride * static_cast<size_t>(rows)));
  if (!bytes) return nullptr;
  CGDataProviderRef provider = CGDataProviderCreateWithCFData(bytes);
  CGColorSpaceRef space = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
  const CGBitmapInfo info = static_cast<CGBitmapInfo>(kCGBitmapByteOrder32Little)
                          | static_cast<CGBitmapInfo>(kCGImageAlphaPremultipliedFirst);
  CGImageRef image = CGImageCreate(static_cast<size_t>(frame.width), static_cast<size_t>(rows), 8, 32, stride, space, info, provider,
                                   nullptr, false, kCGRenderingIntentDefault);
  CGColorSpaceRelease(space);
  CGDataProviderRelease(provider);
  CFRelease(bytes);
  return image;
}

class MacScreen final : public StartupScreen {
 public:
  MacScreen(const StartupScreenDescription& d, ScreenImage image) : desc_(d), image_(std::move(image)) {}
  ~MacScreen() override {
    if (panel_) [panel_ close];
  }

  bool open(std::string& error) {
    // No GUI session (ssh, a daemon): NSApplication would abort. Asked first, so the reason is a sentence.
    CFDictionaryRef session = CGSessionCopyCurrentDictionary();
    if (!session) {
      error = "no window server session";
      return false;
    }
    CFRelease(session);

    [NSApplication sharedApplication];
    // Its bundle says LSUIElement; said again for one started from anywhere else. No Dock icon, no menu bar, never frontmost.
    [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
    [NSApp finishLaunching];

    NSScreen* screen = pick_screen();
    if (!screen) {
      error = "no display";
      return false;
    }
    scale_ = std::max<double>(1.0, screen.backingScaleFactor);
    w_ = static_cast<int>(std::lround(desc_.width_dip * scale_));
    h_ = static_cast<int>(std::lround(desc_.height_dip * scale_));
    const bool rounded = desc_.corners == ScreenCorners::Rounded;
    base_ = compose_screen(desc_, image_.width > 0 ? &image_ : nullptr, w_, h_, scale_, rounded);
    frame_ = base_;
    rounded_ = rounded;
    bar_ = std::min(h_, progress_bar_rows(desc_, scale_));

    // Centred in what the menu bar and the Dock leave of the screen.
    const NSRect area = screen.visibleFrame;
    const NSRect bounds = NSMakeRect(std::round(NSMidX(area) - desc_.width_dip / 2.0), std::round(NSMidY(area) - desc_.height_dip / 2.0),
                                     desc_.width_dip, desc_.height_dip);
    panel_ = [[NSPanel alloc] initWithContentRect:bounds
                                        styleMask:NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel
                                          backing:NSBackingStoreBuffered
                                            defer:NO];
    if (!panel_) {
      error = "NSPanel could not be created";
      return false;
    }
    panel_.releasedWhenClosed = NO;   // ARC's to release
    panel_.hidesOnDeactivate = NO;    // a panel's default is YES, and this process is never the active one
    panel_.opaque = NO;
    panel_.backgroundColor = NSColor.clearColor;
    panel_.hasShadow = YES;
    panel_.animationBehavior = NSWindowAnimationBehaviorNone;
    panel_.collectionBehavior = NSWindowCollectionBehaviorMoveToActiveSpace | NSWindowCollectionBehaviorTransient
                              | NSWindowCollectionBehaviorIgnoresCycle;

    // Two layers that do not overlap, the picture and the bar's rows under it: a tick replaces the band alone, and a translucent
    // corner is never drawn twice. A layer's origin is its bottom left.
    NSView* view = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, desc_.width_dip, desc_.height_dip)];
    CALayer* root = [CALayer layer];
    root.frame = view.bounds;
    view.layer = root;
    view.wantsLayer = YES;
    const double band = bar_ / scale_;
    still_ = [CALayer layer];
    still_.frame = CGRectMake(0, band, desc_.width_dip, desc_.height_dip - band);
    still_.contentsScale = scale_;
    [root addSublayer:still_];
    if (h_ > bar_) set_contents(still_, base_, 0, h_ - bar_);
    if (bar_ > 0) {
      moving_ = [CALayer layer];
      moving_.frame = CGRectMake(0, 0, desc_.width_dip, band);
      moving_.contentsScale = scale_;
      [root addSublayer:moving_];
    }
    panel_.contentView = view;

    start_ = std::chrono::steady_clock::now();
    tick();
    [panel_ orderFrontRegardless];   // orderFront: does nothing for a process that is not active
    [CATransaction flush];
    [panel_ invalidateShadow];       // cut from the pixels just drawn, not from the empty window
    return true;
  }

  // The app closes the screen by its process (starter_mac.mm): a window number means nothing to another process.
  std::string window_id() const override { return std::to_string(getpid()); }

  void pump_until(const std::function<bool()>& done, int timeout_ms) override {
    const auto until = timeout_ms < 0 ? std::chrono::steady_clock::time_point::max()
                                      : std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    while (!closed()) {
      @autoreleasepool {
        if (done()) return;
        const auto now = std::chrono::steady_clock::now();
        if (now >= until) return;
        if (bar_ > 0) tick();
        const double left = timeout_ms < 0 ? 1.0 : std::chrono::duration<double>(until - now).count();
        // A still screen only has to notice the app's end; its close is a signal, which waits for nothing here.
        NSEvent* event = [NSApp nextEventMatchingMask:NSEventMaskAny
                                            untilDate:[NSDate dateWithTimeIntervalSinceNow:std::min(bar_ > 0 ? 1.0 / 60 : 0.1, left)]
                                               inMode:NSDefaultRunLoopMode
                                              dequeue:YES];
        if (event) [NSApp sendEvent:event];
      }
    }
  }

  bool closed() const override { return !panel_ || !panel_.visible; }

 private:
  NSScreen* pick_screen() const {
    NSArray<NSScreen*>* screens = NSScreen.screens;
    if (desc_.monitor == ScreenMonitor::Cursor) {
      const NSPoint cursor = NSEvent.mouseLocation;
      for (NSScreen* screen in screens)
        if (NSMouseInRect(cursor, screen.frame, NO)) return screen;
    }
    return screens.firstObject;   // the one with the menu bar; mainScreen is the key window's
  }

  static void set_contents(CALayer* layer, const ScreenPixels& frame, int from, int rows) {
    CGImageRef image = create_image(frame, from, rows);
    if (!image) return;
    [CATransaction begin];
    [CATransaction setDisableActions:YES];   // or each frame cross-fades into the next
    layer.contents = (__bridge id)image;
    [CATransaction commit];
    CGImageRelease(image);
  }

  void tick() {
    if (bar_ <= 0) return;
    const auto from = static_cast<std::ptrdiff_t>(h_ - bar_) * w_;
    std::copy(base_.bgra.begin() + from, base_.bgra.end(), frame_.bgra.begin() + from);
    const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start_).count();
    draw_progress(frame_, desc_, scale_, rounded_, std::fmod(ms / 1500.0, 1.0));
    set_contents(moving_, frame_, h_ - bar_, bar_);
  }

  StartupScreenDescription desc_;
  ScreenImage image_;
  ScreenPixels base_;
  ScreenPixels frame_;   // base_ with the bar over its bottom rows
  NSPanel* panel_ = nil;
  CALayer* still_ = nil;
  CALayer* moving_ = nil;
  double scale_ = 1.0;
  int w_ = 0;
  int h_ = 0;
  int bar_ = 0;
  bool rounded_ = false;
  std::chrono::steady_clock::time_point start_;
};

}  // namespace

std::unique_ptr<StartupScreen> StartupScreen::show(const StartupScreenDescription& d, std::string& error) {
  ScreenImage image;
  std::string why;
  if (d.png && d.png_size && !decode_png(d.png, d.png_size, image, &why)) {
    error = "the startup screen's PNG would not decode: " + why;
    return nullptr;
  }
  auto screen = std::make_unique<MacScreen>(d, std::move(image));
  if (!screen->open(error)) return nullptr;
  return screen;
}

}  // namespace shenora
