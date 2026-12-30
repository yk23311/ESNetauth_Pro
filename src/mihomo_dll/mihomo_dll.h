#ifndef ESNETAUTH_MIHOMO_DLL_H
#define ESNETAUTH_MIHOMO_DLL_H

#ifdef __cplusplus
extern "C" {
#endif

/* C ABI exported by mihomo.dll (built via Go -buildmode=c-shared -tags with_gvisor).
 * All string arguments and returned strings are UTF-8 encoded.
 *
 * Lifecycle note (Windows):
 *   mihomo.dll embeds the Go runtime. Load it once per process via LoadLibraryExW
 *   (with LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32 on a
 *   canonical full path) and keep it loaded for the lifetime of the process (do not
 *   call FreeLibrary on a valid Go c-shared DLL). Use mihomo_start / mihomo_stop
 *   for repeated start/stop/restart cycles.
 */

/* Redirects mihomo log output (logrus) to log_path (UTF-8, appended with 5 MB rotation).
 * Pass NULL or "" to detach and close any previously opened log file.
 * Returns 0 on success, non-zero on error.
 */
typedef int (__cdecl *mihomo_set_log_file_fn)(const char* log_path);

/* TCP + UDP totals since the DLL was loaded. No connection details exposed. */
typedef void (__cdecl *mihomo_route_totals_fn)(long long* direct, long long* proxied);

/* Per-process TUN re-entries blocked (TCP accepts + UDP packets), and Unix
 * seconds of the last block. Both are zero until the first match.
 */
typedef void (__cdecl *mihomo_loop_stats_fn)(long long* blocked, long long* last_unix);

/* Read-only, minimized desktop connections JSON. Returns UTF-8 bytes excluding
 * NUL, or -1 when unavailable. Only writes when the whole reply fits. */
typedef int (__cdecl *mihomo_connections_fn)(char* buf, int cap);
typedef void (__cdecl *mihomo_cancel_delay_fn)(void);

/* Required to commit subscription updates. Only parses the in-memory provider. */
typedef int (__cdecl *mihomo_validate_provider_fn)(const char* provider);

/* Starts the in-process mihomo core using home_dir and config_path (UTF-8).
 * If home_dir is NULL or empty, defaults to the directory containing config_path.
 * Validates mixed-port, TUN (when enabled), and ExternalController /version readiness.
 * Supports repeated start -> stop -> start cycles.
 * Returns 0 on success, 1 on failure or 2 if failed startup also requires
 * another mihomo_stop call to confirm controller release.
 */
typedef int (__cdecl *mihomo_start_fn)(const char* home_dir, const char* config_path);

/* The isolated hotspot process uses a bounded in-memory IPv4 stack with
 * native TUN disabled. Open after mihomo_start, close before mihomo_stop.
 * One datagram per call, no link-layer header. Buffers remain caller-owned.
 * Open/input return 0 on success or -1 on error. Output returns bytes copied,
 * 0 on an idle poll (75 ms), or -1 on error/close. Provide 65535 bytes.
 * One input and one output thread can run concurrently. Close cancels reads.
 */
typedef int (__cdecl *mihomo_gateway_open_fn)(int mtu);
typedef int (__cdecl *mihomo_gateway_input_fn)(void* data, int length);
typedef int (__cdecl *mihomo_gateway_output_fn)(void* data, int capacity);
typedef void (__cdecl *mihomo_gateway_close_fn)(void);

/* Stops the in-process mihomo core, closing all proxy listeners, TUN, DNS, NTP,
 * active tracked connections, proxies/providers, and external-controller HTTP server,
 * then runs executor.Shutdown() and clears resolver global references.
 * Idempotent: safe to call when already stopped.
 * Returns 0 on success, non-zero on error.
 */
typedef int (__cdecl *mihomo_stop_fn)(void);

/* Returns 1 if the mihomo core is currently running, 0 otherwise. */
typedef int (__cdecl *mihomo_is_running_fn)(void);

/* Copies the last UTF-8 error message into buf (NUL-terminated, UTF-8 boundary safe).
 * Returns the full byte length (excluding NUL), or 0 if no error.
 * If buf is NULL or cap <= 0, only returns the required length (excluding NUL).
 */
typedef int (__cdecl *mihomo_copy_last_error_fn)(char* buf, int cap);

/* Returns a thread-local NUL-terminated UTF-8 string containing the last error
 * (valid on the calling thread until the next call to mihomo_last_error on that thread).
 * Prefer mihomo_copy_last_error for caller-owned buffers.
 */
typedef const char* (__cdecl *mihomo_last_error_fn)(void);

/* Returns a static NUL-terminated UTF-8 version string (e.g. "v1.19.35"). */
typedef const char* (__cdecl *mihomo_version_fn)(void);

#ifdef __cplusplus
}
#endif

#endif
