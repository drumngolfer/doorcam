package com.local.doorcam

import android.content.Context
import android.net.Uri
import java.net.HttpURLConnection
import java.net.URL

class Prefs(ctx: Context) {
    private val sp = ctx.getSharedPreferences("doorcam", Context.MODE_PRIVATE)

    var homeUrl: String
        get() = sp.getString("home", "") ?: ""
        set(v) = sp.edit().putString("home", normalize(v)).apply()
    var remoteUrl: String
        get() = sp.getString("remote", "") ?: ""
        set(v) = sp.edit().putString("remote", normalize(v)).apply()
    var apiKey: String
        get() = sp.getString("key", "") ?: ""
        set(v) = sp.edit().putString("key", v.trim()).apply()
    var notifications: Boolean
        get() = sp.getBoolean("notify", true)
        set(v) = sp.edit().putBoolean("notify", v).apply()

    val configured get() = apiKey.isNotEmpty() && (homeUrl.isNotEmpty() || remoteUrl.isNotEmpty())

    /** Apply a doorcam://pair?home=..&remote=..&key=.. link. */
    fun applyPairing(uri: Uri): Boolean {
        val key = uri.getQueryParameter("key") ?: return false
        apiKey = key
        uri.getQueryParameter("home")?.let { homeUrl = it }
        uri.getQueryParameter("remote")?.let { remoteUrl = it }
        return true
    }

    companion object {
        fun normalize(raw: String): String {
            var s = raw.trim().trimEnd('/')
            if (s.isEmpty()) return ""
            if (!s.startsWith("http://") && !s.startsWith("https://")) s = "http://$s"
            val u = Uri.parse(s)
            if (u.port == -1 && u.scheme == "http") s = "${u.scheme}://${u.host}:8787${u.path ?: ""}"
            return s.trimEnd('/')
        }
    }
}

/** Picks whichever address answers: home network first, then Tailscale. */
object ServerResolver {
    @Volatile var lastGood: String? = null
    @Volatile var lastWasRemote = false

    fun ping(base: String, timeoutMs: Int): Boolean = try {
        val c = URL("$base/api/ping").openConnection() as HttpURLConnection
        c.connectTimeout = timeoutMs
        c.readTimeout = timeoutMs
        val ok = c.responseCode == 200 && c.inputStream.bufferedReader().readText().contains("doorcam")
        c.disconnect()
        ok
    } catch (_: Exception) {
        false
    }

    /** Blocking; call off the main thread. */
    fun resolve(p: Prefs): String? {
        val home = p.homeUrl
        val remote = p.remoteUrl
        if (home.isNotEmpty() && ping(home, 1500)) { lastGood = home; lastWasRemote = false; return home }
        if (remote.isNotEmpty() && ping(remote, 5000)) { lastGood = remote; lastWasRemote = true; return remote }
        // one slower retry of home in case Wi-Fi was just waking up
        if (home.isNotEmpty() && ping(home, 4000)) { lastGood = home; lastWasRemote = false; return home }
        return null
    }
}
