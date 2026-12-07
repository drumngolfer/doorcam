package com.local.doorcam

import android.app.NotificationManager
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.Network
import android.os.Build
import android.os.IBinder
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL

/**
 * Keeps one long-lived connection to the recorder (/api/events, server-sent events)
 * and turns doorbell events into phone notifications. Works on home Wi-Fi or over Tailscale.
 */
class WatchService : Service() {
    @Volatile private var running = false
    @Volatile private var conn: HttpURLConnection? = null
    private var thread: Thread? = null
    private var lastEventId: String? = null
    private val seen = LinkedHashSet<String>()
    private lateinit var prefs: Prefs

    private val netCallback = object : ConnectivityManager.NetworkCallback() {
        // Network changed (left home, Tailscale reconnected...): drop the socket so we re-resolve now.
        override fun onAvailable(network: Network) { conn?.disconnect() }
        override fun onLost(network: Network) { conn?.disconnect() }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        prefs = Prefs(this)
        Notifier.channels(this)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (!prefs.configured || !prefs.notifications) { stopSelf(); return START_NOT_STICKY }
        val n = Notifier.watching(this, "Connecting to recorder…")
        if (Build.VERSION.SDK_INT >= 34) startForeground(Notifier.WATCH_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        else startForeground(Notifier.WATCH_ID, n)
        if (!running) {
            running = true
            getSystemService(ConnectivityManager::class.java).registerDefaultNetworkCallback(netCallback)
            thread = Thread(::loop, "doorcam-events").also { it.start() }
        }
        return START_STICKY
    }

    override fun onDestroy() {
        running = false
        conn?.disconnect()
        thread?.interrupt()
        try { getSystemService(ConnectivityManager::class.java).unregisterNetworkCallback(netCallback) } catch (_: Exception) {}
        super.onDestroy()
    }

    private fun status(text: String) {
        getSystemService(NotificationManager::class.java).notify(Notifier.WATCH_ID, Notifier.watching(this, text))
    }

    private fun loop() {
        var backoff = 3000L
        while (running) {
            val base = ServerResolver.resolve(prefs)
            if (base == null) {
                status("Can't reach recorder · retrying (Tailscale on?)")
                sleep(backoff)
                backoff = (backoff * 2).coerceAtMost(60000)
                continue
            }
            try {
                val c = URL("$base/api/events").openConnection() as HttpURLConnection
                conn = c
                c.connectTimeout = 8000
                c.readTimeout = 70000 // server pings every 25s
                c.setRequestProperty("x-api-key", prefs.apiKey)
                c.setRequestProperty("Accept", "text/event-stream")
                lastEventId?.let { c.setRequestProperty("Last-Event-ID", it) }
                if (c.responseCode == 401) {
                    status("Access key rejected · open DoorCam settings")
                    sleep(60000)
                    continue
                }
                status("Watching for doorbell events · " + if (ServerResolver.lastWasRemote) "via Tailscale" else "home network")
                backoff = 3000L
                readEvents(c, base)
            } catch (_: Exception) {
                // dropped: fall through and reconnect
            } finally {
                conn?.disconnect()
                conn = null
            }
            if (running) sleep(1500)
        }
    }

    private fun readEvents(c: HttpURLConnection, base: String) {
        var type = "message"
        var id: String? = null
        val data = StringBuilder()
        c.inputStream.bufferedReader().use { r ->
            while (running) {
                val line = r.readLine() ?: return
                when {
                    line.isEmpty() -> {
                        if (data.isNotEmpty()) handle(type, id, data.toString(), base)
                        type = "message"; id = null; data.setLength(0)
                    }
                    line.startsWith(":") -> {}
                    line.startsWith("event:") -> type = line.substring(6).trim()
                    line.startsWith("id:") -> id = line.substring(3).trim()
                    line.startsWith("data:") -> { if (data.isNotEmpty()) data.append('\n'); data.append(line.substring(5).trim()) }
                }
            }
        }
    }

    private fun handle(type: String, id: String?, data: String, base: String) {
        if (id != null) {
            lastEventId = id
            if (!seen.add(id)) return
            if (seen.size > 200) seen.remove(seen.first())
        }
        val j = try { JSONObject(data) } catch (_: Exception) { return }
        when (type) {
            "doorbell" -> Notifier.doorbell(
                this,
                j.optString("kind"),
                j.optString("cameraName", "Doorbell"),
                if (j.isNull("clipId")) null else j.optString("clipId").ifEmpty { null },
                j.optString("subtype"),
            )
            "clip_ready" -> {
                val clipId = j.optString("id")
                val thumb = j.optString("thumb").takeIf { it.isNotEmpty() && !j.isNull("thumb") }
                Thread {
                    val bmp = thumb?.let { fetch("$base/media/thumbs/$it") }
                    Notifier.clipReady(this, clipId, Notifier.decode(bmp))
                }.start()
            }
        }
    }

    private fun fetch(url: String): ByteArray? = try {
        val c = URL(url).openConnection() as HttpURLConnection
        c.connectTimeout = 5000; c.readTimeout = 10000
        c.setRequestProperty("x-api-key", prefs.apiKey)
        val b = if (c.responseCode == 200) c.inputStream.readBytes() else null
        c.disconnect(); b
    } catch (_: Exception) { null }

    private fun sleep(ms: Long) = try { Thread.sleep(ms) } catch (_: InterruptedException) {}

    companion object {
        fun sync(ctx: Context) {
            val p = Prefs(ctx)
            val i = Intent(ctx, WatchService::class.java)
            if (p.configured && p.notifications) ctx.startForegroundService(i) else ctx.stopService(i)
        }
    }
}
