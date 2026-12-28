#ifndef ESNETAUTH_HOST_H
#define ESNETAUTH_HOST_H

#include <stddef.h>
#include <stdint.h>
#include <wchar.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  if defined(ESNETAUTH_HOST_EXPORTS)
#    define ESNETAUTH_HOST_API __declspec(dllexport)
#  else
#    define ESNETAUTH_HOST_API __declspec(dllimport)
#  endif
#  define ESNETAUTH_HOST_CALL __cdecl
#else
#  define ESNETAUTH_HOST_API
#  define ESNETAUTH_HOST_CALL
#endif

/* Starts the embedded HTTP API + authentication + proxy backend in a background thread.
 * config_path: UTF-16 path to config.json (NULL or empty uses L"config.json").
 * probe_url: optional UTF-16 HTTP probe URL (NULL or empty uses default probe URL).
 * Returns 0 on success (HTTP listener is bound and ready), non-zero on failure.
 * Supports start -> stop -> start cycles.
 */
ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_start(const wchar_t* config_path,
                                                                const wchar_t* probe_url);

/* Stops the background backend thread cleanly and waits for teardown to complete.
 * Resets exit_requested once teardown completes. Safe to call multiple times or when not running.
 */
ESNETAUTH_HOST_API void ESNETAUTH_HOST_CALL esnetauth_host_stop(void);

/* Stops the background backend thread and waits up to timeout_ms milliseconds.
 * Returns 1 if the backend is stopped (or was not running), 0 if the wait timed out.
 * Safe to call multiple times or when not running.
 */
ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_stop_timeout(uint32_t timeout_ms);

/* Returns 1 if the background backend thread is currently running, 0 otherwise. */
ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_is_running(void);

/* Returns 1 if POST /api/shutdown {exit:true} requested backend exit, 0 otherwise.
 * In embedded host mode the backend never calls ExitProcess; GUI owns process exit.
 */
ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_exit_requested(void);

/* Returns the currently bound HTTP API port (0 if not running). */
ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_host_port(void);

/* Thread-local instance credential. Empty when stopped. Do not persist or log it. */
ESNETAUTH_HOST_API const char* ESNETAUTH_HOST_CALL esnetauth_host_token(void);

/* Copies the last UTF-8 error message into buf (NUL-terminated, UTF-8 boundary safe)
 * under internal synchronization. Returns the full length in bytes (excluding NUL),
 * or 0 if no error. If buf is NULL or cap is 0, only returns the length.
 */
ESNETAUTH_HOST_API size_t ESNETAUTH_HOST_CALL esnetauth_host_copy_last_error(char* buf, size_t cap);

/* Returns a thread-local copy of the last UTF-8 error message from esnetauth_host_start
 * (empty string if none). Prefer esnetauth_host_copy_last_error for caller-owned buffers.
 */
ESNETAUTH_HOST_API const char* ESNETAUTH_HOST_CALL esnetauth_host_last_error(void);

/* Runs the legacy console CLI in-process (--headless / --help / --check-config / once / run).
 * A leading "--headless" argument at argv[1] is stripped automatically.
 */
ESNETAUTH_HOST_API int ESNETAUTH_HOST_CALL esnetauth_headless_main(int argc, wchar_t** argv);

#ifdef __cplusplus
}
#endif

#endif
