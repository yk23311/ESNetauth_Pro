package com.esnetauth.hunan

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.util.Log

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        if (intent?.action != Intent.ACTION_BOOT_COMPLETED) return
        try {
            if (!ConfigStore.configFile(context).isFile) return
            val config = ConfigStore.load(context)
            when (bootAction(Build.VERSION.SDK_INT, config.enabled, config.autoAuth)) {
                BootAction.SKIP -> return
                BootAction.PROMPT -> {
                    // Android 15+ forbids starting a dataSync service from BOOT_COMPLETED.
                    if (context.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) !=
                        PackageManager.PERMISSION_GRANTED) return
                    val manager = context.getSystemService(NotificationManager::class.java) ?: return
                    manager.createNotificationChannel(
                        NotificationChannel(BOOT_CHANNEL, "开机认证提醒", NotificationManager.IMPORTANCE_DEFAULT)
                    )
                    val open = PendingIntent.getActivity(
                        context, 0, Intent(context, MainActivity::class.java),
                        PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
                    )
                    manager.notify(BOOT_NOTIFICATION, Notification.Builder(context, BOOT_CHANNEL)
                        .setSmallIcon(R.drawable.ic_stat_netauth)
                        .setContentTitle(context.getString(R.string.app_name))
                        .setContentText("点按打开应用并启动校园网认证")
                        .setContentIntent(open)
                        .setAutoCancel(true)
                        .build())
                }
                BootAction.START -> context.startForegroundService(
                    Intent(context, ESNetauthService::class.java).setAction(ESNetauthService.ACTION_START)
                )
            }
        } catch (e: Exception) {
            Log.e(TAG, "Boot completed: unable to prepare authentication", e)
        }
    }

    companion object {
        private const val TAG = "ESNetauthBootReceiver"
        private const val BOOT_CHANNEL = "esnetauth_boot"
        private const val BOOT_NOTIFICATION = 1002
    }
}
