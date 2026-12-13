/* fps_limiter.h — frame-rate governor (windowed + terminal builds) */
#ifndef FPS_LIMITER_H
#define FPS_LIMITER_H

#ifdef __cplusplus
extern "C" {
#endif

/* Initialize. Call once AFTER glfwInit() (the GLFW hi-res timer is the clock).
 * target_fps <= 0 means uncapped. */
void   fps_init(double target_fps);

/* Change the target at runtime (e.g. from the framerate menu). 0 = uncapped. */
void   fps_set_target(double target_fps);

/* Current target (0 = uncapped). Handy for menu labels. */
double fps_get_target(void);

/* 1 (default) = busy-wait the last ~1 ms of each frame for precise pacing.
 * 0 = sleep-only: near-zero CPU, ~1-2 ms jitter.
 * Prefer 0 in the terminal build so the game doesn't burn a core next to KSA. */
void   fps_set_spin(int enabled);

/* Pace the loop. Call exactly once per frame, AFTER presenting
 * (glfwSwapBuffers / term_present). Blocks until the next frame deadline. */
void   fps_wait(void);

/* Release OS resources (Windows timer resolution). Call at shutdown. */
void   fps_shutdown(void);

#ifdef __cplusplus
}
#endif
#endif /* FPS_LIMITER_H */