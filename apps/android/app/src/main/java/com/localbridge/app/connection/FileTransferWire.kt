package com.localbridge.app.connection

import android.util.JsonReader
import android.util.JsonToken
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.StringReader
import java.net.ProtocolException
import java.nio.ByteBuffer
import java.util.Locale
import java.util.UUID

internal enum class FileCommand {
    Offer, Request, Data, Waiting, Paused, Blocked, Saving, Done, Rejected, Abort, Failed, SenderPaused, Canceled, SenderFailed,
}

internal data class FileCursor(val index: Int, val offset: Long)

internal data class FileFrame(val command: FileCommand, val id: UUID, val body: ByteArray = ByteArray(0)) {
    val cursor: FileCursor get() = ByteBuffer.wrap(body).let { FileCursor(it.int, it.long) }

    fun encode(): ByteArray = ByteBuffer.allocate(4 + headerSize + body.size)
        .putInt(-(headerSize + body.size)).put((command.ordinal + 1).toByte())
        .putLong(id.mostSignificantBits).putLong(id.leastSignificantBits).put(body).array()

    companion object {
        const val headerSize = 17
        const val cursorSize = 12
        const val chunkSize = 256 * 1024
        const val maxManifest = 2 * 1024 * 1024
        const val maxLength = headerSize + maxManifest

        fun decode(frame: ByteArray): FileFrame {
            if (frame.size < headerSize) throw ProtocolException("File frame header")
            val buffer = ByteBuffer.wrap(frame)
            val command = FileCommand.entries.getOrNull(buffer.get().toInt() - 1) ?: throw ProtocolException("File command")
            val id = UUID(buffer.long, buffer.long)
            val validLength = when (command) {
                FileCommand.Offer -> buffer.remaining() in 1..maxManifest
                FileCommand.Request -> buffer.remaining() == cursorSize
                FileCommand.Data -> buffer.remaining() in cursorSize + 1..cursorSize + chunkSize
                else -> !buffer.hasRemaining()
            }
            if (id == UUID(0, 0) || !validLength) throw ProtocolException("File frame contents")
            return FileFrame(command, id, frame.copyOfRange(headerSize, frame.size))
        }

        fun withCursor(command: FileCommand, id: UUID, cursor: FileCursor, dataLength: Int = 0) = FileFrame(command, id,
            ByteBuffer.allocate(cursorSize + dataLength).putInt(cursor.index).putLong(cursor.offset).array())
    }
}

internal data class TransferEntry(val parent: Int, val name: String, val size: Long, val hash: String?) {
    val isDirectory: Boolean get() = size == -1L
    val isPhoto: Boolean get() = parent == -1 && !isDirectory && FileManifest.isPhoto(name)
}

internal object FileManifest {
    const val maxItems = 8192
    const val maxDepth = 64
    private const val maxNameBytes = 230
    private val photos = setOf("jpg", "jpeg", "jfif", "png", "apng", "heic", "heif", "webp", "gif", "bmp", "tif", "tiff", "avif", "dng", "jxl")
    private val reserved = setOf("CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$") +
        listOf("COM", "LPT").flatMap { prefix -> "123456789¹²³".map { prefix + it } }

    fun isPhoto(name: String): Boolean = name.substringAfterLast('.', "").lowercase(Locale.ROOT) in photos

    fun portableName(name: String): String {
        val safe = StringBuilder()
        val codePoints = name.codePoints().iterator()
        var bytes = 0
        while (codePoints.hasNext()) {
            val point = codePoints.nextInt()
            val text = if (Character.isISOControl(point) || point in 0xd800..0xdfff ||
                point < 128 && point.toChar() in "<>:\"/\\|?*") "_" else String(Character.toChars(point))
            bytes += text.toByteArray(Charsets.UTF_8).size
            if (bytes > maxNameBytes) break
            safe.append(text)
        }
        val result = safe.toString().trimEnd(' ', '.').ifEmpty { "_" }
        val stem = result.substringBefore('.').trimEnd(' ').uppercase(Locale.ROOT)
        return if (stem in reserved) portableName("_$result") else result
    }

    fun numberedName(name: String, suffix: Int, directory: Boolean): String {
        val split = if (directory) -1 else name.lastIndexOf('.')
        return if (split < 0) "$name ($suffix)" else "${name.substring(0, split)} ($suffix)${name.substring(split)}"
    }

    fun encode(entries: List<TransferEntry>): ByteArray {
        validate(entries)
        return toJson(entries).toString().toByteArray(Charsets.UTF_8).also {
            if (it.size > FileFrame.maxManifest) throw ProtocolException("File manifest length")
        }
    }

    fun decode(payload: ByteArray): List<TransferEntry> {
        val text = Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(payload)).toString()
        val entries = mutableListOf<TransferEntry>()
        JsonReader(StringReader(text)).use { reader ->
            reader.beginArray()
            while (reader.hasNext()) {
                if (entries.size >= maxItems) throw ProtocolException("File manifest item count")
                entries.add(readEntry(reader))
            }
            reader.endArray()
            if (reader.peek() != JsonToken.END_DOCUMENT) throw ProtocolException("Unexpected file manifest data")
        }
        validate(entries)
        return entries
    }

    private fun readEntry(reader: JsonReader): TransferEntry {
        var parent: Int? = null
        var name: String? = null
        var size: Long? = null
        var hash: String? = null
        val fields = mutableSetOf<String>()
        reader.beginObject()
        while (reader.hasNext()) {
            val field = reader.nextName()
            if (!fields.add(field)) throw ProtocolException("Duplicate file manifest field")
            when (field) {
                "parent" -> { reader.requireToken(JsonToken.NUMBER); parent = reader.nextInt() }
                "name" -> { reader.requireToken(JsonToken.STRING); name = reader.nextString() }
                "size" -> { reader.requireToken(JsonToken.NUMBER); size = reader.nextLong() }
                "hash" -> if (reader.peek() == JsonToken.NULL) reader.nextNull() else {
                    reader.requireToken(JsonToken.STRING)
                    hash = reader.nextString()
                }
                else -> throw ProtocolException("Unexpected file manifest field")
            }
        }
        reader.endObject()
        return TransferEntry(parent ?: throw ProtocolException("File item parent"), name ?: throw ProtocolException("File item name"),
            size ?: throw ProtocolException("File item size"), hash)
    }

    private fun JsonReader.requireToken(token: JsonToken) {
        if (peek() != token) throw ProtocolException("File item field type")
    }

    fun toJson(entries: List<TransferEntry>) = JSONArray().apply {
        for (entry in entries) put(JSONObject().put("parent", entry.parent).put("name", entry.name)
            .put("size", entry.size).put("hash", entry.hash))
    }

    fun fromJson(array: JSONArray): List<TransferEntry> {
        if (array.length() > maxItems) throw ProtocolException("File manifest item count")
        return List(array.length()) { index ->
            val item = array.getJSONObject(index)
            if (item.keys().asSequence().any { it !in setOf("parent", "name", "size", "hash") }) throw JSONException("File item field")
            val parent = item["parent"] as? Int ?: throw JSONException("File item parent")
            val size = when (val value = item["size"]) {
                is Int -> value.toLong()
                is Long -> value
                else -> throw JSONException("File item size")
            }
            val name = item["name"] as? String ?: throw JSONException("File item name")
            val hash = if (item.has("hash")) item["hash"] as? String ?: throw JSONException("File item digest") else null
            TransferEntry(parent, name, size, hash)
        }
    }

    fun validate(entries: List<TransferEntry>) {
        if (entries.size !in 1..maxItems) throw ProtocolException("File manifest item count")
        val depths = IntArray(entries.size)
        var total = 0L
        for ((index, entry) in entries.withIndex()) {
            if (entry.parent !in -1 until index || entry.parent >= 0 && !entries[entry.parent].isDirectory ||
                entry.name != portableName(entry.name) || entry.size < -1 ||
                if (entry.isDirectory) entry.hash != null else !LanWire.isId(entry.hash)) throw ProtocolException("File manifest item")
            depths[index] = if (entry.parent < 0) 0 else depths[entry.parent] + 1
            if (depths[index] >= maxDepth || Long.MAX_VALUE - total < entry.size) throw ProtocolException("File manifest limits")
            total += entry.size.coerceAtLeast(0)
        }
    }
}
