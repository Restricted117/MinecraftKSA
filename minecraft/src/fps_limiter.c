/* fps_limiter.c
 *
 * Absolute-deadline frame pacing on the GLFW hi-res timer:
 *   - deadlines advance by a fixed period (no long-term drift),
 *   - big overshoots (hitch / breakpoint) resync instead of catch-up bursts,
 *   - sleeps until ~1 ms before the deadline, then optionally spins.
 *
 * Single-threaded: call from the render thread only.
 */
#if !defined(_WIN32) && !defined(_POSIX_C_SOURCE)
#define _POSIX_C_SOURCE 199309L          /* nanosleep under strict -std=c99 */
#endif

#include "fps_limiter.h"

#include <stdint.h>
#include <stdio.h>
#include <GLFW/glfw3.h>

#ifdef _WIN32
  #ifndef WIN32_LEAN_AND_MEAN
  #define WIN32_LEAN_AND_MEAN
  #endif
  #ifndef NOMINMAX
  #define NOMINMAX
  #endif
  #include <windows.h>
  #include <timeapi.h>   /* timeBeginPeriod/timeEndPeriod — winmm, already linked */
#else
  #include <time.h>
#endif

static uint64_t s_freq   = 0;    /* timer ticks per second */
static uint64_t s_period = 0;    /* ticks per frame; 0 = uncapped */
static uint64_t s_next   = 0;    /* next frame deadline (absolute ticks) */
static double   s_target = 0.0;
static int      s_spin   = 1;
static int      s_timer_raised = 0;

static void sleep_ms(int ms) {
#ifdef _WIN32
    Sleep((DWORD)ms);
#else
    struct timespec ts;
    ts.tv_sec  = ms / 1000;
    ts.tv_nsec = (long)(ms % 1000) * 1000000L;
    nanosleep(&ts, NULL);
#endif
}

void fps_init(double target_fps) {
    s_freq = glfwGetTimerFrequency();
    if (s_freq == 0) {
        fprintf(stderr, "fps_limiter: GLFW timer unavailable (call after glfwInit); limiting disabled\n");
        s_period = 0;
        return;
    }
#ifdef _WIN32
    /* 1 ms Sleep granularity while the limiter is alive (refcounted, safe
       even if the audio backend already raised it). */
    if (timeBeginPeriod(1) == 0) s_timer_raised = 1;
#endif
    fps_set_target(target_fps);
}

void fps_set_target(double target_fps) {
    if (target_fps < 0.0) target_fps = 0.0;
    uint64_t period = (s_freq != 0 && target_fps > 0.0)
                    ? (uint64_t)((double)s_freq / target_fps + 0.5)
                    : 0;
    if (period == s_period && target_fps == s_target) return;   /* no-op */
    s_target = target_fps;
    s_period = period;
    s_next   = glfwGetTimerValue() + s_period;
}

double fps_get_target(void) { return s_target; }

void fps_set_spin(int enabled) { s_spin = enabled ? 1 : 0; }

void fps_wait(void) {
    if (s_period == 0) return;                    /* uncapped */

    uint64_t now = glfwGetTimerValue();

    /* More than a full frame late (hitch, debugger, world-gen stall):
       resync rather than bursting uncapped frames to "catch up". */
    if (now >= s_next + s_period) {
        s_next = now + s_period;
        return;
    }

    const uint64_t slack = s_freq / 1000;         /* ~1 ms */
    while (now + slack < s_next) {
        double ms = (double)(s_next - now) * 1000.0 / (double)s_freq - 1.0;
        sleep_ms(ms >= 1.0 ? (int)ms : 1);
        now = glfwGetTimerValue();
    }
    if (s_spin) {
        while (glfwGetTimerValue() < s_next) { /* spin the last ~1 ms */ }
    }
    s_next += s_period;
}

void fps_shutdown(void) {
#ifdef _WIN32
    if (s_timer_raised) { timeEndPeriod(1); s_timer_raised = 0; }
#endif
    s_period = 0;
    s_target = 0.0;
}