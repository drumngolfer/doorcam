package com.local.doorcam

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory

object Notifier {
    const val CH_RING = "rings"
    const val CH_MOTION = "motion"
    const val CH_WATCH = "watch"
    const val WATCH_ID = 1

    fun channels(ctx: Context) {
        val nm = ctx.getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel(CH_RING, "Doorbell rings", NotificationManager.IMPORTANCE_HIGH).apply {
            description = "Someone pressed the doorbell"
        })
        nm.createNotificationChannel(NotificationChannel(CH_MOTION, "Motion", NotificationManager.IMPORTANCE_DEFAULT).apply {
            description = "Motion detected at the door"
        })
        nm.createNotificationChannel(NotificationChannel(CH_WATCH, "Background connection", NotificationManager.IMPORTANCE_MIN).apply {
            description = "Shown while DoorCam listens for doorbell events"
            setShowBadge(false)
        })
    }

    fun openIntent(ctx: Context, clipId: String?): PendingIntent {
        val i = Intent(ctx, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP
            if (clipId != null) putExtra("clipId", clipId)
        }
        return PendingIntent.getActivity(ctx, (clipId ?: "main").hashCode(), i, PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
    }

    fun watching(ctx: Context, text: String): Notification =
        Notification.Builder(ctx, CH_WATCH)
            .setSmallIcon(R.drawable.ic_stat_bell)
            .setContentTitle("DoorCam")
            .setContentText(text)
            .setOngoing(true)
            .setContentIntent(openIntent(ctx, null))
            .build()

    private val shown = HashMap<String, Triple<String, String, String>>() // clipId -> (channel,title,text)

    fun doorbell(ctx: Context, kind: String, camera: String, clipId: String?, subtype: String) {
        val ring = kind == "ding"
        val title = if (ring) "Someone is at the door" else "Motion at $camera"
        val text = if (ring) "$camera · tap to watch" else (if (subtype == "human") "Person detected · tap to watch" else "Tap to watch")
        val ch = if (ring) CH_RING else CH_MOTION
        val n = Notification.Builder(ctx, ch)
            .setSmallIcon(R.drawable.ic_stat_bell)
            .setContentTitle(title)
            .setContentText(text)
            .setAutoCancel(true)
            .setCategory(if (ring) Notification.CATEGORY_CALL else Notification.CATEGORY_EVENT)
            .setWhen(System.currentTimeMillis())
            .setShowWhen(true)
            .setContentIntent(openIntent(ctx, clipId))
            .build()
        val id = (clipId ?: System.currentTimeMillis().toString()).hashCode()
        if (clipId != null) {
            // a ring during an ongoing motion clip should upgrade the alert
            val prev = shown[clipId]
            if (prev != null && prev.first == CH_RING && !ring) return
            shown[clipId] = Triple(ch, title, text)
        }
        ctx.getSystemService(NotificationManager::class.java).notify(id, n)
    }

    /** When the clip finishes, add its thumbnail to the existing alert (silently). */
    fun clipReady(ctx: Context, clipId: String, thumb: Bitmap?) {
        val prev = shown[clipId] ?: return
        val b = Notification.Builder(ctx, prev.first)
            .setSmallIcon(R.drawable.ic_stat_bell)
            .setContentTitle(prev.second)
            .setContentText("Recording ready · tap to watch")
            .setAutoCancel(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openIntent(ctx, clipId))
        if (thumb != null) {
            b.setLargeIcon(thumb)
            b.setStyle(Notification.BigPictureStyle().bigPicture(thumb).setSummaryText("Recording ready"))
        }
        ctx.getSystemService(NotificationManager::class.java).notify(clipId.hashCode(), b.build())
        if (shown.size > 50) shown.clear()
    }

    fun decode(bytes: ByteArray?): Bitmap? = bytes?.let { BitmapFactory.decodeByteArray(it, 0, it.size) }
}
