cmake_minimum_required(VERSION 3.20)
project(ESNetauth_Pro VERSION 3.1.0 LANGUAGES C)
# Keep the numeric CMake version, expose the same SemVer as the desktop client.
set(ESN_APP_VERSION "${PROJECT_VERSION}-rc8")

set(CMAKE_C_STANDARD 11)
set(CMAKE_C_STANDARD_REQUIRED ON)
set(CMAKE_C_EXTENSIONS OFF)
if(CMAKE_C_COMPILER_ID MATCHES "GNU|Clang")
    add_compile_options(-Wall -Wextra -Werror)
endif()

add_library(na_core STATIC
    src/core/crypto/md5.c
    src/core/crypto/aes128.c
    src/core/crypto/hunan_cipher.c
    src/core/protocol/local_time.c
    src/core/protocol/xml_build.c
    src/core/protocol/xml_parse.c
    src/core/protocol/protocol.c
    src/core/config/json.c
    src/core/config/config.c
    src/core/log/log.c
    src/core/session/policy.c
    src/core/session/engine.c
    src/core/session/persist.c
    src/core/net/portal.c
    src/core/net/flow.c
    src/core/net/transport.c
    src/core/http/http_client.c
    src/core/http/http_server.c
)
target_include_directories(na_core PUBLIC src/core)
if(ANDROID)
    target_compile_definitions(na_core PUBLIC NA_PLATFORM_ANDROID=1)
endif()

file(GLOB_RECURSE na_core_files CONFIGURE_DEPENDS
     "${CMAKE_CURRENT_SOURCE_DIR}/src/core/*.c" "${CMAKE_CURRENT_SOURCE_DIR}/src/core/*.h")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS ${na_core_files})
foreach(source IN LISTS na_core_files)
    file(READ "${source}" contents)
    string(TOLOWER "${contents}" contents)
    if(contents MATCHES "(^|\n)[ \t]*#[ \t]*include[ \t]*[<\"](windows|winsock2|ws2tcpip|unistd|jni)\\.h[>\"]")
        message(FATAL_ERROR "Platform include in core: ${source}")
    endif()
endforeach()

if(WIN32)
    set(NA_MIHOMO_DLL_PATH "" CACHE FILEPATH "Path to the tested and installed mihomo.dll")
    set(_na_mihomo_install_path "${NA_MIHOMO_DLL_PATH}")
    if(_na_mihomo_install_path STREQUAL "")
        if(EXISTS "${CMAKE_CURRENT_BINARY_DIR}/mihomo.dll")
            set(_na_mihomo_install_path "${CMAKE_CURRENT_BINARY_DIR}/mihomo.dll")
        else()
            set(_na_mihomo_install_path "${CMAKE_CURRENT_SOURCE_DIR}/build/mihomo.dll")
        endif()
    endif()

    add_library(na_win32 STATIC
        src/port/win32/adapter_win32.c
        src/port/win32/console_win32.c
        src/port/win32/net_win32.c
        src/port/win32/http_socket_win32.c
        src/port/win32/time_win32.c
        src/port/win32/fs_win32.c
        src/port/win32/protect_win32.c
    )
    target_include_directories(na_win32 PRIVATE src/core)
    target_compile_definitions(na_win32 PRIVATE WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
    target_link_libraries(na_win32 PUBLIC ws2_32 bcrypt shell32 iphlpapi advapi32 crypt32)
    add_library(na_web STATIC
        src/apps/websrv/api.c
        src/apps/websrv/links.c
        src/apps/websrv/link_worker.c
        src/apps/websrv/config_api.c
        src/apps/websrv/proxy.c
        src/apps/websrv/wifi.c
        src/apps/websrv/runner.c
    )
    target_include_directories(na_web PUBLIC src/apps/websrv)
    target_include_directories(na_web PRIVATE src/port/win32 src/mihomo_dll)
    target_compile_definitions(na_web PRIVATE NA_VERSION="${ESN_APP_VERSION}")
    target_link_libraries(na_web PUBLIC na_core na_win32 winhttp wininet)

    add_library(ESNetauthProHost SHARED
        src/apps/host/host.c
        src/apps/console/console_cli.c
    )
    set_target_properties(ESNetauthProHost PROPERTIES PREFIX "")
    target_include_directories(ESNetauthProHost PUBLIC src/apps/host)
    target_include_directories(ESNetauthProHost PRIVATE src/apps/console src/port/win32)
    target_compile_definitions(ESNetauthProHost PRIVATE NA_VERSION="${ESN_APP_VERSION}" WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
    target_link_libraries(ESNetauthProHost PRIVATE na_web)
    if(MINGW)
        target_link_options(ESNetauthProHost PRIVATE -static)
    endif()
endif()

# A plain build produces only the product; tests live behind -DBUILD_TESTING=ON
# so that build/ never mixes test executables with the shipped binaries.
option(BUILD_TESTING "Build the test suite" OFF)
include(CTest)
if(BUILD_TESTING)
    add_executable(test_crypto tests/test_crypto.c)
    target_link_libraries(test_crypto PRIVATE na_core)
    foreach(case_name IN ITEMS md5 aes roundtrip auth keep_first state)
        add_test(NAME crypto.${case_name} COMMAND test_crypto ${case_name})
    endforeach()
    set_tests_properties(crypto.auth crypto.keep_first crypto.state
                         PROPERTIES WORKING_DIRECTORY "${CMAKE_CURRENT_SOURCE_DIR}/tests/vectors")
    add_executable(test_protocol tests/test_protocol.c)
    target_link_libraries(test_protocol PRIVATE na_core)
    foreach(case_name IN ITEMS local_time xml xml_envelope xml_fields xml_attributes xml_characters xml_encoding
            error_code classify policy platform_uses_dynamic)
        add_test(NAME protocol.${case_name} COMMAND test_protocol ${case_name})
    endforeach()
    add_executable(test_http tests/test_http.c)
    target_link_libraries(test_http PRIVATE na_core)
    foreach(case_name IN ITEMS length chunked invalid binding timeout)
        add_test(NAME http.${case_name} COMMAND test_http ${case_name})
    endforeach()
    if(WIN32)
        # Test-only legacy standalone console & web executables (not shipped in product builds).
        add_executable(ESNetauth_Pro src/apps/console/main.c src/apps/console/console_cli.c)
        target_compile_definitions(ESNetauth_Pro PRIVATE NA_VERSION="${ESN_APP_VERSION}" WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_include_directories(ESNetauth_Pro PRIVATE src/apps/console src/port/win32)
        target_link_libraries(ESNetauth_Pro PRIVATE na_core na_win32)
        add_executable(ESNetauth_Pro_web src/apps/websrv/main.c)
        target_compile_definitions(ESNetauth_Pro_web PRIVATE NA_VERSION="${ESN_APP_VERSION}" WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_include_directories(ESNetauth_Pro_web PRIVATE src/port/win32)
        target_link_libraries(ESNetauth_Pro_web PRIVATE na_web)
        if(MINGW)
            target_link_options(ESNetauth_Pro PRIVATE -static -municode)
            target_link_options(ESNetauth_Pro_web PRIVATE -static -municode)
        endif()

        add_executable(test_host_dll tests/test_host_dll.c)
        target_compile_definitions(test_host_dll PRIVATE WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_link_libraries(test_host_dll PRIVATE ws2_32)
        add_dependencies(test_host_dll ESNetauthProHost)
        foreach(case_name IN ITEMS lifecycle_restart shutdown_no_exit headless_cli port_fallback)
            add_test(NAME host_dll.${case_name} COMMAND test_host_dll ${case_name})
            set_tests_properties(host_dll.${case_name} PROPERTIES TIMEOUT 15)
        endforeach()
        add_executable(test_mihomo_dll tests/test_mihomo_dll.c)
        target_compile_definitions(test_mihomo_dll PRIVATE WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_include_directories(test_mihomo_dll PRIVATE src/mihomo_dll)
        target_link_libraries(test_mihomo_dll PRIVATE ws2_32 shell32 advapi32)
        foreach(case_name IN ITEMS lifecycle_restart error_handling)
            add_test(NAME mihomo_dll.${case_name}
                COMMAND test_mihomo_dll ${case_name} "${_na_mihomo_install_path}")
            set_tests_properties(mihomo_dll.${case_name} PROPERTIES TIMEOUT 25 SKIP_RETURN_CODE 77)
        endforeach()
        add_test(NAME single_exe.headless_cli
            COMMAND powershell.exe -NoProfile -ExecutionPolicy Bypass
                    -File "${CMAKE_CURRENT_SOURCE_DIR}/tests/test_single_exe_cli.ps1"
                    -ExePath "${CMAKE_CURRENT_SOURCE_DIR}/gui/ESNetauthPro.Gui/bin/Release/net10.0/ESNetauth_Pro.exe")
        set_tests_properties(single_exe.headless_cli PROPERTIES TIMEOUT 25 SKIP_RETURN_CODE 77)
        find_program(DOTNET_EXECUTABLE dotnet)
        if(DOTNET_EXECUTABLE)
            add_custom_target(build_updater_tests ALL
                COMMAND "${DOTNET_EXECUTABLE}" build "${CMAKE_CURRENT_SOURCE_DIR}/tests/UpdaterTests/UpdaterTests.csproj" -c Release --nologo -v q
                COMMENT "Building UpdaterTests (Release)")
            add_test(NAME updater.unit_tests
                COMMAND "${DOTNET_EXECUTABLE}" run --no-build --project "${CMAKE_CURRENT_SOURCE_DIR}/tests/UpdaterTests/UpdaterTests.csproj" -c Release)
            set_tests_properties(updater.unit_tests PROPERTIES TIMEOUT 30)
            add_custom_target(build_gui_v3_tests ALL
                COMMAND "${DOTNET_EXECUTABLE}" build "${CMAKE_CURRENT_SOURCE_DIR}/tests/GuiV3/GuiV3.csproj" -c Release --nologo -v q
                COMMENT "Building offline desktop model tests (Release)")
            add_test(NAME gui.links_and_theme COMMAND "${DOTNET_EXECUTABLE}" run --no-build
                --project "${CMAKE_CURRENT_SOURCE_DIR}/tests/GuiV3/GuiV3.csproj" -c Release)
            set_tests_properties(gui.links_and_theme PROPERTIES TIMEOUT 30)
            add_custom_target(build_live_connections_tests ALL
                COMMAND "${DOTNET_EXECUTABLE}" build "${CMAKE_CURRENT_SOURCE_DIR}/tests/LiveConnections/LiveConnections.csproj" -c Release --nologo -v q
                COMMENT "Building offline connection panel tests (Release)")
            add_test(NAME gui.live_connections COMMAND "${DOTNET_EXECUTABLE}" run --no-build
                --project "${CMAKE_CURRENT_SOURCE_DIR}/tests/LiveConnections/LiveConnections.csproj" -c Release)
            set_tests_properties(gui.live_connections PROPERTIES TIMEOUT 30)
            add_custom_target(build_hotspot_tests ALL
                COMMAND "${DOTNET_EXECUTABLE}" build "${CMAKE_CURRENT_SOURCE_DIR}/tests/Hotspot/Hotspot.csproj" -c Release --nologo -v q
                COMMENT "Building offline hotspot and loopback tests (Release)")
            add_test(NAME gui.hotspot COMMAND "${DOTNET_EXECUTABLE}" run --no-build
                --project "${CMAKE_CURRENT_SOURCE_DIR}/tests/Hotspot/Hotspot.csproj" -c Release)
            set_tests_properties(gui.hotspot PROPERTIES TIMEOUT 30)
        endif()

        add_test(NAME installer.paths COMMAND powershell.exe -NoProfile -ExecutionPolicy Bypass
                 -File "${CMAKE_CURRENT_SOURCE_DIR}/tests/UpdaterTests/InstallerPaths.ps1")
        add_executable(test_links tests/test_links.c)
        target_include_directories(test_links PRIVATE src/port/win32)
        target_link_libraries(test_links PRIVATE na_web)
        add_test(NAME links.manager COMMAND test_links)
        add_executable(test_link_worker tests/test_link_worker.c)
        target_include_directories(test_link_worker PRIVATE src/port/win32)
        target_link_libraries(test_link_worker PRIVATE na_web)
        add_test(NAME links.worker COMMAND test_link_worker)
        add_executable(test_links_integration tests/test_links_integration.c)
        target_include_directories(test_links_integration PRIVATE src/port/win32)
        target_link_libraries(test_links_integration PRIVATE na_web)
        add_test(NAME links.integration COMMAND test_links_integration)
        add_executable(test_proxy tests/test_proxy.c)
        target_include_directories(test_proxy PRIVATE src/port/win32 src/mihomo_dll)
        target_link_libraries(test_proxy PRIVATE na_web)
        add_test(NAME proxy.offline COMMAND test_proxy)
        add_executable(test_cli_timeouts tests/test_cli_timeouts.c)
        target_include_directories(test_cli_timeouts PRIVATE src/apps/console src/port/win32)
        target_compile_definitions(test_cli_timeouts PRIVATE NA_VERSION="${ESN_APP_VERSION}" WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_link_libraries(test_cli_timeouts PRIVATE na_core na_win32)
        add_test(NAME console.timeouts COMMAND test_cli_timeouts)
        add_executable(test_p3_config tests/test_p3_config.c)
        target_link_libraries(test_p3_config PRIVATE na_core na_win32)
        add_test(NAME p3.config_migration COMMAND test_p3_config)
        add_executable(test_p3_http tests/test_p3_http.c tests/p3_http_client.c)
        target_link_libraries(test_p3_http PRIVATE na_core na_win32)
        foreach(case_name IN ITEMS body framing empty port_commit)
            add_test(NAME p3.http_${case_name} COMMAND test_p3_http ${case_name})
            set_tests_properties(p3.http_${case_name} PROPERTIES TIMEOUT 10)
        endforeach()
        add_executable(test_p3_api tests/test_p3_api.c tests/p3_http_client.c tests/stub_server.c)
        target_compile_definitions(test_p3_api PRIVATE WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_include_directories(test_p3_api PRIVATE src/port/win32)
        target_link_libraries(test_p3_api PRIVATE na_web)
        foreach(case_name IN ITEMS config_get config_post config_corrupt apply port_only apply_delete_fail auth online probe_classification probe_fallback sys logs commands disabled_command origin_guard e2e root_404 wait_pump force_logout
                header_policy request_policy external_guard stale_session force_logout_wait config_snapshot
                cleanup_connect_unblocked cleanup_expired_24h cleanup_term_14 cleanup_term_timeout
                force_logout_unvalidatable force_logout_refused_connect
                sessions_config shutdown_protection proxy_remap_delay auto_auth wifi_gates proxy_defaults
                proxy_bypass_processes proxy_rules)
            add_test(NAME p3.api_${case_name} COMMAND test_p3_api ${case_name})
            set_tests_properties(p3.api_${case_name} PROPERTIES TIMEOUT 10)
        endforeach()
        add_test(NAME p4.empty_credentials COMMAND test_p3_api empty_credentials)
        set_tests_properties(p4.empty_credentials PROPERTIES TIMEOUT 10)
        foreach(case_name IN ITEMS selfcheck dual_stack port_fallback ipv6_occupied)
            add_test(NAME p5.${case_name}
                COMMAND powershell.exe -NoProfile -ExecutionPolicy Bypass
                        -File "${CMAKE_CURRENT_SOURCE_DIR}/tests/test_p5_web.ps1"
                        -WebExe "$<TARGET_FILE:ESNetauth_Pro_web>" -Case ${case_name})
            set_tests_properties(p5.${case_name} PROPERTIES TIMEOUT 15)
        endforeach()
        set_tests_properties(p5.dual_stack p5.ipv6_occupied PROPERTIES SKIP_RETURN_CODE 77)
        add_executable(test_p2 tests/test_p2.c tests/stub_server.c)
        target_compile_definitions(test_p2 PRIVATE WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_link_libraries(test_p2 PRIVATE na_core na_win32)
        foreach(case_name IN ITEMS portal_open portal_redirect portal_untrusted_host portal_untrusted_port
                portal_fallback portal_unrelated portal_failure portal_timeout
                portal_fallback_200 portal_fallback_302_portal portal_fallback_301
                portal_fallback_all_timeout portal_fallback_dns_failed portal_fallback_binding
                engine_fallback_streak
                probe_binding probe_timeout_streak
                session_liveness
                ticket_ok ticket_102 ticket_missing ticket_garbage auth_incomplete auth_keep_host auth_term_port
                auth_state_host auth_state_same auth_state_empty cleanup_interrupted cleanup_accepted cleanup_rejected
                cleanup_unusable cleanup_unwritable retry_102 keep_ok keep_14 keep_timeout
                state_codes session_sequence session_loopback session_two_hours term_0 term_14 term_unconfirmed
                command_reauth auto_auth_disabled auto_auth_runtime_toggle flow_platform_selection flow_android_dynamic session_portal_mac session_adapter_mac)
            add_test(NAME p2.${case_name} COMMAND test_p2 ${case_name})
            set_tests_properties(p2.${case_name} PROPERTIES TIMEOUT 10)
        endforeach()
        add_test(NAME p4.event_feedback COMMAND test_p2 event_feedback)
        set_tests_properties(p4.event_feedback PROPERTIES TIMEOUT 10)
        add_executable(test_p2_win32 tests/test_p2_win32.c tests/stub_server.c)
        target_compile_definitions(test_p2_win32 PRIVATE WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_include_directories(test_p2_win32 PRIVATE src/port/win32)
        target_link_libraries(test_p2_win32 PRIVATE na_core na_win32)
        add_dependencies(test_p2_win32 ESNetauth_Pro)
        foreach(case_name IN ITEMS adapter_rank console_once)
            add_test(NAME p2.${case_name} COMMAND test_p2_win32 ${case_name})
            set_tests_properties(p2.${case_name} PROPERTIES TIMEOUT 10)
        endforeach()
        add_executable(test_win32_net tests/test_win32_net.c)
        target_compile_definitions(test_win32_net PRIVATE WIN32_LEAN_AND_MEAN _WIN32_WINNT=0x0A00)
        target_include_directories(test_win32_net PRIVATE src/port/win32)
        target_link_libraries(test_win32_net PRIVATE na_core na_win32)
        foreach(case_name IN ITEMS tcp tcp_bound udp)
            add_test(NAME win32.${case_name}_loopback COMMAND test_win32_net ${case_name})
            set_tests_properties(win32.${case_name}_loopback PROPERTIES TIMEOUT 10)
        endforeach()
        add_test(NAME win32.wait_pump_deadline COMMAND test_win32_net wait_pump_deadline)
        set_tests_properties(win32.wait_pump_deadline PROPERTIES TIMEOUT 10)
        add_executable(test_config tests/test_config.c)
        target_link_libraries(test_config PRIVATE na_core na_win32)
        foreach(case_name IN ITEMS json config platform_log)
            add_test(NAME config.${case_name} COMMAND test_config ${case_name})
        endforeach()
        add_test(NAME session.persist COMMAND test_config session_persist)
        add_test(NAME session.trust COMMAND test_config session_trust)
        add_test(NAME session.acl COMMAND test_config session_acl)
        if(MINGW AND CMAKE_C_COMPILER_ID STREQUAL "GNU")
            target_compile_definitions(test_p3_api PRIVATE NA_TEST_FILE_READ_WRAP)
            target_link_options(test_p3_api PRIVATE "-Wl,--wrap=na_pf_file_read")
            if(CMAKE_SIZEOF_VOID_P EQUAL 8)
                target_compile_definitions(test_config PRIVATE NA_TEST_REPLACE_WRAP)
                target_link_options(test_config PRIVATE "-Wl,--wrap=__imp_ReplaceFileW")
                add_test(NAME win32.replace_recovery COMMAND test_config replace_recovery)
                add_test(NAME win32.replace_recovery_cas COMMAND test_config replace_recovery_cas)
            endif()
        endif()
        foreach(case_name IN ITEMS help check invalid)
            add_test(NAME console.${case_name} COMMAND "${CMAKE_COMMAND}"
                "-Dmode=${case_name}" "-Dconsole=$<TARGET_FILE:ESNetauth_Pro>"
                "-Dwork=${CMAKE_CURRENT_BINARY_DIR}" -P "${CMAKE_CURRENT_SOURCE_DIR}/tests/test_console.cmake")
        endforeach()
        # Tests must start without MinGW's runtime DLLs on PATH (libwinpthread).
        if(MINGW)
            foreach(target IN ITEMS test_crypto test_protocol test_http test_p3_config test_p3_http
                    test_cli_timeouts test_links test_link_worker test_links_integration test_proxy test_p3_api test_p2 test_p2_win32 test_win32_net test_config test_host_dll test_mihomo_dll)
                if(TARGET ${target})
                    target_link_options(${target} PRIVATE -static)
                endif()
            endforeach()
        endif()
    endif()
endif()

# Optional native install step: copies ESNetauthProHost.dll and README.md into a target
# directory; the GUI build (`dotnet build gui/ESNetauthPro.Gui/ESNetauthPro.Gui.csproj -c Release`)
# automatically copies build/ESNetauthProHost.dll alongside ESNetauth_Pro.exe.
if(WIN32)
    install(TARGETS ESNetauthProHost RUNTIME DESTINATION .)
    install(FILES "${_na_mihomo_install_path}" DESTINATION . OPTIONAL)
    install(FILES packaging/bypass_processes.txt DESTINATION .)
    install(FILES packaging/bypass_processes.txt DESTINATION . RENAME bypass_processes.default.txt)
    install(FILES packaging/rules.txt DESTINATION .)
    install(FILES packaging/rules.txt DESTINATION . RENAME rules.default.txt)
    install(FILES README.md LICENSE THIRD-PARTY-NOTICES.txt DESTINATION .)
endif()
