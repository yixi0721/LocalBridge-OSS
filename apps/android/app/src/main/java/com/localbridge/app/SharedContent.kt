package com.localbridge.app

import android.content.ContentResolver
import android.content.Intent
import android.net.Uri
import androidx.core.content.IntentCompat
import com.localbridge.app.connection.ConnectedDevice
import com.localbridge.app.connection.FileManifest
import com.localbridge.app.connection.LanBridge
import com.localbridge.app.connection.TransferText
import java.util.UUID

internal sealed class SharedContent {
    class Files(val uris: List<Uri>) : SharedContent()
    class Text(val value: String) : SharedContent()
    data object Unsupported : SharedContent()

    private var consumed = false

    fun canSendTo(device: ConnectedDevice): Boolean = when (this) {
        is Files -> device.online
        is Text -> device.online && device.textReady
        Unsupported -> false
    }

    fun send(bridge: LanBridge?, peer: String): UUID? {
        if (consumed || bridge == null || bridge.snapshot.devices.none { it.id == peer && canSendTo(it) }) return null
        val batch = when (this) {
            is Files -> bridge.sendDocuments(peer, uris)
            is Text -> bridge.sendText(peer, value)
            Unsupported -> null
        }
        if (batch != null) consumed = true
        return batch
    }

    companion object {
        fun fromIntent(intent: Intent): SharedContent? = when (intent.action) {
            Intent.ACTION_SEND, Intent.ACTION_SEND_MULTIPLE -> try {
                readShare(intent)
            } catch (_: RuntimeException) {
                // The exported Activity can receive a malformed parcel from another app.
                Unsupported
            }
            else -> null
        }

        private fun readShare(intent: Intent): SharedContent {
            val multiple = intent.action == Intent.ACTION_SEND_MULTIPLE
            val streams = if (multiple) {
                IntentCompat.getParcelableArrayListExtra(intent, Intent.EXTRA_STREAM, Uri::class.java).orEmpty()
            } else {
                listOfNotNull(IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java))
            }
            val clip = intent.clipData
            val granted = if (clip == null) emptySet() else (0 until clip.itemCount).mapNotNull { clip.getItemAt(it).uri }.toSet()
            val uris = streams.ifEmpty { granted.toList() }
            if (uris.isNotEmpty()) {
                // Only the URIs attached to the share participate in Android's temporary read grant.
                if (intent.flags and Intent.FLAG_GRANT_READ_URI_PERMISSION == 0 || uris.size > FileManifest.maxItems ||
                    uris.any { it.scheme != ContentResolver.SCHEME_CONTENT || it.authority.isNullOrBlank() || it !in granted }) {
                    return Unsupported
                }
                return Files(uris.distinct())
            }
            if (intent.hasExtra(Intent.EXTRA_STREAM)) return Unsupported

            val parts = if (multiple) intent.getCharSequenceArrayListExtra(Intent.EXTRA_TEXT).orEmpty()
                else listOfNotNull(intent.getCharSequenceExtra(Intent.EXTRA_TEXT))
            val text = parts.ifEmpty {
                if (clip == null) emptyList() else (0 until clip.itemCount).mapNotNull { clip.getItemAt(it).text }
            }.joinToString("\n")
            return if (TransferText.isValid(text)) Text(text) else Unsupported
        }
    }
}
