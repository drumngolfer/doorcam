package com.local.doorcam

import android.annotation.SuppressLint
import android.app.Activity
import android.content.Intent
import android.graphics.Color
import android.net.Uri
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.text.InputType
import android.view.Gravity
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Switch
import android.widget.TextView

class SettingsActivity : Activity() {
    private lateinit var prefs: Prefs
    private lateinit var home: EditText
    private lateinit var remote: EditText
    private lateinit var key: EditText
    private lateinit var notify: Switch
    private lateinit var result: TextView
    private lateinit var battery: Button

    private val fg = Color.parseColor("#e8ecf2")
    private val muted = Color.parseColor("#8d97a7")

    @SuppressLint("SetTextI18n")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = Prefs(this)
        val dp = resources.displayMetrics.density
        val col = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding((20 * dp).toInt(), (28 * dp).toInt(), (20 * dp).toInt(), (28 * dp).toInt())
        }
        fun label(t: String, hint: String? = null) {
            col.addView(TextView(this).apply { text = t; setTextColor(fg); textSize = 15f; setPadding(0, (16 * dp).toInt(), 0, (4 * dp).toInt()) })
            if (hint != null) col.addView(TextView(this).apply { text = hint; setTextColor(muted); textSize = 12f })
        }
        fun field(v: String, h: String, password: Boolean = false) = EditText(this).apply {
            setText(v); hint = h; setTextColor(fg); setHintTextColor(muted); isSingleLine = true
            inputType = if (password) InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD else InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            col.addView(this, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))
        }

        col.addView(TextView(this).apply { text = "DoorCam setup"; setTextColor(fg); textSize = 22f })
        col.addView(TextView(this).apply {
            text = "Easiest: on the recorder computer open DoorCam in a browser → Settings → Pair phone, and scan the QR code with your camera. Or fill this in by hand."
            setTextColor(muted); textSize = 13f; setPadding(0, (6 * dp).toInt(), 0, 0)
        })

        label("Home address", "The recorder computer on your Wi-Fi, e.g. 192.168.1.20:8787")
        home = field(prefs.homeUrl, "192.168.x.x:8787")
        label("Away address (Tailscale)", "The recorder's Tailscale IP or name, e.g. 100.x.y.z:8787. Tailscale must be on to use it.")
        remote = field(prefs.remoteUrl, "100.x.y.z:8787")
        label("Access key", "\"apiKey\" from config.json on the recorder")
        key = field(prefs.apiKey, "access key", password = true)

        notify = Switch(this).apply {
            text = "Doorbell notifications"; setTextColor(fg); textSize = 15f; isChecked = prefs.notifications
            setPadding(0, (20 * dp).toInt(), 0, (8 * dp).toInt())
        }
        col.addView(notify, LinearLayout.LayoutParams(MATCH_PARENT, WRAP_CONTENT))

        battery = Button(this).apply {
            setOnClickListener {
                startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:$packageName")))
            }
        }
        col.addView(battery)

        result = TextView(this).apply { setTextColor(muted); textSize = 13f; setPadding(0, (12 * dp).toInt(), 0, 0) }
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.END; setPadding(0, (16 * dp).toInt(), 0, 0) }
        row.addView(Button(this).apply { text = "Test"; setOnClickListener { test() } })
        row.addView(Button(this).apply { text = "Save"; setOnClickListener { save() } })
        col.addView(result)
        col.addView(row)

        setContentView(ScrollView(this).apply { setBackgroundColor(Color.parseColor("#0e1116")); addView(col) })
    }

    override fun onResume() {
        super.onResume()
        val pm = getSystemService(PowerManager::class.java)
        val exempt = pm.isIgnoringBatteryOptimizations(packageName)
        battery.text = if (exempt) "Background alerts: allowed ✓" else "Allow alerts in background (recommended)"
        battery.isEnabled = !exempt
    }

    private fun store() {
        prefs.homeUrl = home.text.toString()
        prefs.remoteUrl = remote.text.toString()
        prefs.apiKey = key.text.toString()
        prefs.notifications = notify.isChecked
    }

    @SuppressLint("SetTextI18n")
    private fun test() {
        store()
        result.text = "Testing…"
        Thread {
            val h = prefs.homeUrl.takeIf { it.isNotEmpty() }?.let { if (ServerResolver.ping(it, 2500)) "✓ reachable" else "✗ not reachable" } ?: "not set"
            val r = prefs.remoteUrl.takeIf { it.isNotEmpty() }?.let { if (ServerResolver.ping(it, 5000)) "✓ reachable" else "✗ not reachable (is Tailscale on?)" } ?: "not set"
            runOnUiThread { result.text = "Home: $h\nAway: $r" }
        }.start()
    }

    private fun save() {
        store()
        if (!prefs.configured) { result.text = "Enter an address and the access key."; return }
        WatchService.sync(this)
        setResult(RESULT_OK)
        finish()
    }
}
