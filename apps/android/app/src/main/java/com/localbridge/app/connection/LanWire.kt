package com.localbridge.app.connection

import android.util.JsonReader
import android.util.JsonToken
import org.json.JSONObject
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.StringReader
import java.net.ProtocolException
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.util.concurrent.TimeUnit
import java.util.concurrent.locks.ReentrantLock
import javax.net.ssl.SSLSocket
import kotlin.concurrent.withLock

internal data class Packet(
    val t: String,
    val id: String? = null,
    val name: String? = null,
    val port: Int? = null,
    val open: Boolean? = null,
    val value: String? = null,
    val allow: Boolean? = null,
)

internal object LanWire {
    const val discoveryPort = 45842
    const val hotspotProbePort = 45843
    const val hotspotProbeSize = 320
    const val maxDatagram = 512
    const val maxFrame = 4096
    private val hotspotProbe = """{"t":"probe","v":1}""".padEnd(hotspotProbeSize).toByteArray(Charsets.US_ASCII)
    private val hexDigits = "0123456789abcdef"

    fun isHotspotProbe(data: ByteArray, length: Int): Boolean =
        length == hotspotProbeSize && data.size >= length && hotspotProbe.indices.all { data[it] == hotspotProbe[it] }

    fun encode(packet: Packet): ByteArray = JSONObject().apply {
        put("v", 1)
        put("t", packet.t)
        put("id", packet.id)
        put("name", packet.name)
        put("port", packet.port)
        put("open", packet.open)
        put("value", packet.value)
        put("allow", packet.allow)
    }.toString().toByteArray(Charsets.UTF_8)

    fun decode(data: ByteArray, length: Int = data.size): Packet {
        var version: Int? = null
        var type: String? = null
        var id: String? = null
        var name: String? = null
        var port: Int? = null
        var open: Boolean? = null
        var value: String? = null
        var allow: Boolean? = null
        val json = StringReader(Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(data, 0, length)).toString())
        try {
            JsonReader(json).use { reader ->
                reader.beginObject()
                while (reader.hasNext()) {
                    when (reader.nextName()) {
                        "v" -> version = reader.number()
                        "t" -> type = reader.text()
                        "id" -> id = reader.text()
                        "name" -> name = reader.text()
                        "port" -> port = reader.number()
                        "open" -> open = reader.nextBoolean()
                        "value" -> value = reader.text()
                        "allow" -> allow = reader.nextBoolean()
                        else -> throw ProtocolException("Unexpected LocalBridge field")
                    }
                }
                reader.endObject()
                if (reader.peek() != JsonToken.END_DOCUMENT) throw ProtocolException("Unexpected LocalBridge data")
            }
        } catch (_: IllegalStateException) {
            throw ProtocolException("Invalid LocalBridge message")
        } catch (_: NumberFormatException) {
            throw ProtocolException("Invalid LocalBridge number")
        }
        if (version != 1 || type.isNullOrEmpty()) throw ProtocolException("LocalBridge protocol version or message")
        return Packet(type!!, id, name, port, open, value, allow)
    }

    private fun JsonReader.text(): String {
        if (peek() != JsonToken.STRING) throw ProtocolException("Expected LocalBridge text")
        return nextString()
    }

    private fun JsonReader.number(): Int {
        if (peek() != JsonToken.NUMBER) throw ProtocolException("Expected LocalBridge number")
        return nextInt()
    }

    fun name(value: String?): String? = value?.trim()?.takeIf { label ->
        label.length in 1..40 && label.none { it.isISOControl() || Character.getType(it) == Character.FORMAT.toInt() }
    }

    fun isId(value: String?): Boolean = value?.length == 64 && value.all { it in hexDigits }

    fun bytes(value: String): ByteArray = ByteArray(value.length / 2) { index ->
        ((hexDigits.indexOf(value[index * 2]) shl 4) or hexDigits.indexOf(value[index * 2 + 1])).toByte()
    }

    fun hex(value: ByteArray): String = buildString(value.size * 2) {
        for (byte in value) {
            append(hexDigits[(byte.toInt() ushr 4) and 15])
            append(hexDigits[byte.toInt() and 15])
        }
    }

    fun identity(certificate: ByteArray): String = hex(MessageDigest.getInstance("SHA-256").digest(certificate))

    fun pairHash(label: String, server: String, client: String, first: ByteArray, second: ByteArray? = null): ByteArray {
        return MessageDigest.getInstance("SHA-256").apply {
            update("LocalBridge v1/$label\u0000".toByteArray(Charsets.US_ASCII))
            update(bytes(server))
            update(bytes(client))
            update(first)
            if (second != null) update(second)
        }.digest()
    }
}

internal class Channel(private val socket: SSLSocket) {
    data class Message(val packet: Packet? = null, val file: FileFrame? = null)

    private val input = DataInputStream(socket.inputStream)
    private val output = DataOutputStream(socket.outputStream)
    private val writer = ReentrantLock()

    fun timeout(milliseconds: Int) { socket.soTimeout = milliseconds }

    fun close() { try { socket.close() } catch (_: IOException) { } }

    fun read(): Packet = checkNotNull(readActive(false).packet)

    fun readActive(allowFiles: Boolean, allowText: Boolean = false): Message {
        val length = input.readInt()
        if (allowFiles && length in -FileFrame.maxLength..-FileFrame.headerSize) {
            return Message(file = FileFrame.decode(ByteArray(-length).also(input::readFully)))
        }
        val limit = if (allowText) TransferText.maxFrame else LanWire.maxFrame
        if (length !in 1..limit) throw ProtocolException("LocalBridge frame length")
        val data = ByteArray(length)
        input.readFully(data)
        val packet = LanWire.decode(data)
        if (length > LanWire.maxFrame && packet.t != "text") throw ProtocolException("LocalBridge frame length")
        return Message(packet = packet)
    }

    fun write(packet: Packet) = writer.withLock { writePacket(packet) }

    fun writeIf(packet: () -> Packet?): Boolean = writer.withLock {
        writePacket(packet() ?: return false)
        true
    }

    fun tryWriteVerificationCode(value: String, allowed: () -> Boolean): Boolean {
        if (!writer.tryLock(250, TimeUnit.MILLISECONDS)) return false
        try {
            if (!allowed()) return false
            writePacket(Packet("verificationCode", value = value))
            return true
        } finally {
            writer.unlock()
        }
    }

    private fun writePacket(packet: Packet) {
        val body = LanWire.encode(packet)
        val limit = if (packet.t == "text") TransferText.maxFrame else LanWire.maxFrame
        if (body.size > limit) throw ProtocolException("LocalBridge frame length")
        val frame = ByteBuffer.allocate(4 + body.size).putInt(body.size).put(body).array()
        output.write(frame)
        output.flush()
    }

    fun writeFile(frame: FileFrame) = writer.withLock {
        output.write(frame.encode())
        output.flush()
    }
}
