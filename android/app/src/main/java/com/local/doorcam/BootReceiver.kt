package com.local.doorcam

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        try { WatchService.sync(context) } catch (_: Exception) {}
    }
}
