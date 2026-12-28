package com.esnetauth.hunan

import java.io.IOException
import java.nio.file.Files

/** Plain JVM tests. Uses temporary files and fake handles, never loads libnetauth. */
fun main() {
    for (sdk in listOf(26, 34, 35, 36)) {
        check(bootAction(sdk, false, false) == BootAction.SKIP)
        check(bootAction(sdk, false, true) == BootAction.SKIP)
        check(bootAction(sdk, true, false) == BootAction.SKIP)
        check(bootAction(sdk, true, true) == if (sdk < 35) BootAction.START else BootAction.PROMPT)
    }
    val directory = Files.createTempDirectory("netauth-config-test").toFile()
    val live = directory.resolve("config.json")
    val released = mutableListOf<Long>()
    try {
        live.writeText("old")
        val bytes = "new".toByteArray()
        // Invalid input and engine creation failure must leave the live revision unchanged.
        var created = false
        for (failure in listOf("portal", "username", "password")) {
            val result = runCatching {
                commitConfig(live, bytes, validate = { failure }, create = { created = true; 1L })
            }
            check(result.exceptionOrNull()?.message == failure)
            check(!created && live.readText() == "old")
        }
        check(runCatching { commitConfig(live, bytes, create = { 0L }) }.isFailure)
        check(live.readText() == "old")
        val diskError = runCatching {
            commitConfig(live, bytes, create = { 9L }, destroy = { released.add(it) },
                replace = { _, _ -> throw IOException("simulated disk failure") })
        }
        check(diskError.exceptionOrNull() is IOException)
        check(released == listOf(9L) && live.readText() == "old")
        val committed = commitConfig(live, bytes,
            validate = { it.writeText("normalized"); null },
            create = {
                check(it.readText() == "normalized" && live.readText() == "old")
                10L
            },
            destroy = { released.add(it) })
        check(committed == 10L && released == listOf(9L) && live.readText() == "normalized")
        check(directory.listFiles()?.toList() == listOf(live))
        println("Android boot policy and configuration commit tests passed")
    } finally {
        live.delete()
        directory.delete()
    }
}
