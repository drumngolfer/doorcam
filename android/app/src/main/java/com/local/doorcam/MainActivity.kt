package com.local.doorcam

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.DownloadManager
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.view.Gravity
import android.view.View
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.webkit.CookieManager
import android.webkit.JavascriptInterface
import android.webkit.WebChromeClient
import android.webkit.WebResourceError
import android.webkit.WebResourceRequest
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Button
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import java.net.URLEncoder

class MainActivity : Activity() {
    private lateinit var prefs: Prefs
    private lateinit var web: WebView
    private lateinit var cover: LinearLayout
    private lateinit var message: TextView
    private lateinit var root: FrameLayout
    private var base: String? = null
    private var loadedAt = 0L
    private var pendingClip: String? = null
    private var fullscreenView: View? = null

    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = Prefs(this)
        Notifier.channels(this)

        web = WebView(this).apply {
            setBackgroundColor(Color.parseColor("#0e1116"))
            settings.javaScriptEnabled = true
            settings.domStorageEnabled = true
            settings.mediaPlaybackRequiresUserGesture = false
            addJavascriptInterface(Bridge(), "DoorCamApp")
            webViewClient = object : WebViewClient() {
                override fun onReceivedError(view: WebView, req: WebResourceRequest, err: WebResourceError) {
                    if (req.isForMainFrame) showMessage("Lost connection to the recorder.")
                }
                override fun onPageFinished(view: WebView, url: String) {
                    if (!url.contains("/auth")) cover.visibility = View.GONE
                }
            }
            webChromeClient = object : WebChromeClient() {
                override fun onShowCustomView(view: View, callback: CustomViewCallback) {
                    fullscreenView = view
                    root.addView(view, FrameLayout.LayoutParams(MATCH_PARENT, MATCH_PARENT))
                    web.visibility = View.GONE
                }
                override fun onHideCustomView() {
                    fullscreenView?.let { root.removeView(it) }
                    fullscreenView = null
                    web.visibility = View.VISIBLE
                }
            }
            setDownloadListener { url, _, _, _, _ -> download(url) }
        }
        CookieManager.getInstance().setAcceptCookie(true)

        val dp = resources.displayMetrics.density
        message = TextView(this).apply { setTextColor(Color.parseColor("#e8ecf2")); textSize = 16f; gravity = Gravity.CENTER }
        cover = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            setBackgroundColor(Color.parseColor("#0e1116"))
            setPadding((24 * dp).toInt(), 0, (24 * dp).toInt(), 0)
            addView(message, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
            val row = LinearLayout(this@MainActivity).apply { gravity = Gravity.CENTER; setPadding(0, (16 * dp).toInt(), 0, 0) }
            row.addView(Button(this@MainActivity).apply { text = "Retry"; setOnClickListener { connect(force = true) } })
            row.addView(Button(this@MainActivity).apply { text = "Settings"; setOnClickListener { openSettings() } })
            addView(row)
        }
        root = FrameLayout(this).apply {
            addView(web, FrameLayout.LayoutParams(MATCH_PARENT, MATCH_PARENT))
            addView(cover, FrameLayout.LayoutParams(MATCH_PARENT, MATCH_PARENT))
        }
        setContentView(root)

        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
        }
        handleIntent(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIntent(intent)
    }

    private fun handleIntent(i: Intent?) {
        val data = i?.data
        if (data?.scheme == "doorcam" && data.host == "pair") {
            if (prefs.applyPairing(data)) {
                Toast.makeText(this, "Paired with recorder", Toast.LENGTH_SHORT).show()
                base = null
            }
        }
        pendingClip = i?.getStringExtra("clipId")
        i?.removeExtra("clipId")
        if (!prefs.configured) { openSettings(); return }
        WatchService.sync(this)
        val clip = pendingClip
        if (clip != null && base != null && cover.visibility == View.GONE) {
            pendingClip = null
            web.evaluateJavascript("location.hash='clip=$clip'", null)
        } else {
            connect(force = base == null)
        }
    }

    override fun onResume() {
        super.onResume()
        // Coming back after a while (maybe left home): check we still reach the same address.
        if (prefs.configured && base != null && System.currentTimeMillis() - loadedAt > 3 * 60000) connect(force = false)
    }

    private fun connect(force: Boolean) {
        if (!prefs.configured) return
        if (force || base == null) showMessage("Connecting…", buttons = false)
        val previous = base
        Thread {
            val stillOk = !force && previous != null && ServerResolver.ping(previous, 2000)
            val found = if (stillOk) previous else ServerResolver.resolve(prefs)
            runOnUiThread {
                if (found == null) {
                    base = null
                    showMessage("Can't reach the DoorCam recorder.\n\nAt home: make sure you're on Wi-Fi and the recorder computer is on.\nAway: turn on Tailscale.")
                } else if (found != previous || force) {
                    load(found)
                } else {
                    loadedAt = System.currentTimeMillis()
                }
            }
        }.start()
    }

    private fun load(b: String) {
        base = b
        loadedAt = System.currentTimeMillis()
        val clip = pendingClip
        pendingClip = null
        val next = if (clip != null) "/#clip=$clip" else "/"
        val body = "key=" + URLEncoder.encode(prefs.apiKey, "UTF-8") + "&next=" + URLEncoder.encode(next, "UTF-8")
        web.postUrl("$b/auth", body.toByteArray())
    }

    private fun showMessage(text: String, buttons: Boolean = true) {
        message.text = text
        (cover.getChildAt(1) as View).visibility = if (buttons) View.VISIBLE else View.INVISIBLE
        cover.visibility = View.VISIBLE
    }

    private fun openSettings() {
        startActivityForResult(Intent(this, SettingsActivity::class.java), 2)
    }

    @Deprecated("Deprecated in Java")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == 2) {
            if (prefs.configured) { base = null; connect(force = true) }
            else showMessage("DoorCam isn't set up yet.")
        }
    }

    private fun download(url: String) {
        try {
            var name = Uri.parse(url).lastPathSegment ?: "doorcam.mp4"
            val isApk = name.endsWith(".apk")
            if (isApk) name = "DoorCam-update-${System.currentTimeMillis() / 1000}.apk"
            val req = DownloadManager.Request(Uri.parse(url))
                .addRequestHeader("x-api-key", prefs.apiKey)
                .setTitle(if (isApk) "DoorCam app update" else name)
                .setNotificationVisibility(DownloadManager.Request.VISIBILITY_VISIBLE_NOTIFY_COMPLETED)
            if (isApk) {
                req.setMimeType("application/vnd.android.package-archive")
                req.setDestinationInExternalPublicDir(Environment.DIRECTORY_DOWNLOADS, name)
            } else {
                req.setDestinationInExternalPublicDir(Environment.DIRECTORY_MOVIES, "DoorCam/$name")
            }
            getSystemService(DownloadManager::class.java).enqueue(req)
            Toast.makeText(this, if (isApk) "Downloading update…" else "Saving to Movies/DoorCam", Toast.LENGTH_SHORT).show()
        } catch (e: Exception) {
            Toast.makeText(this, "Download failed: ${e.message}", Toast.LENGTH_LONG).show()
        }
    }

    @Deprecated("Deprecated in Java")
    @Suppress("DEPRECATION")
    override fun onBackPressed() {
        if (fullscreenView != null) { web.webChromeClient?.onHideCustomView(); return }
        if (cover.visibility == View.VISIBLE) { super.onBackPressed(); return }
        web.evaluateJavascript("window.doorcamBack && window.doorcamBack()") { r ->
            if (r != "true") runOnUiThread { moveTaskToBack(true) }
        }
    }

    inner class Bridge {
        @JavascriptInterface
        fun openSettings() = runOnUiThread { this@MainActivity.openSettings() }

        @JavascriptInterface
        fun download(url: String) = runOnUiThread { this@MainActivity.download(url) }

        /** versionCode of this app, so the web page can offer an update. */
        @JavascriptInterface
        fun appVersion(): String = try {
            val info = packageManager.getPackageInfo(packageName, 0)
            (if (Build.VERSION.SDK_INT >= 28) info.longVersionCode else @Suppress("DEPRECATION") info.versionCode.toLong()).toString()
        } catch (_: Exception) { "0" }
    }
}
