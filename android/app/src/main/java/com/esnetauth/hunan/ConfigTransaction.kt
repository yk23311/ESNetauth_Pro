package com.esnetauth.hunan

import java.io.File
import java.io.FileOutputStream
import java.nio.file.Files
import java.nio.file.StandardCopyOption

internal enum class BootAction { SKIP, PROMPT, START }

internal fun bootAction(sdk: Int, enabled: Boolean, autoAuth: Boolean): BootAction = when {
    !enabled || !autoAuth -> BootAction.SKIP
    sdk >= 35 -> BootAction.PROMPT
    else -> BootAction.START
}

/** The live file and previous engine stay untouched until the candidate is ready. */
internal fun commitConfig(
    target: File,
    bytes: ByteArray,
    validate: (File) -> String? = { null },
    create: ((File) -> Long)? = null,
    destroy: (Long) -> Unit = {},
    replace: (File, File) -> Unit = { staged, live ->
        Files.move(staged.toPath(), live.toPath(),
            StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
    },
): Long {
    val staged = File.createTempFile("config-", ".tmp", checkNotNull(target.parentFile))
    var handle = 0L
    try {
        FileOutputStream(staged).use { out ->
            out.write(bytes)
            out.fd.sync()
        }
        validate(staged)?.let { throw IllegalArgumentException(it) }
        if (create != null) {
            handle = create(staged)
            check(handle != 0L) { "无法初始化新引擎" }
        }
        replace(staged, target)
        return handle
    } catch (failure: Throwable) {
        if (handle != 0L) destroy(handle)
        throw failure
    } finally {
        staged.delete()
    }
}
