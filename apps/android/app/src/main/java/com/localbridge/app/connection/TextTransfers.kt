package com.localbridge.app.connection

import android.net.Uri
import android.util.AtomicFile
import org.json.JSONObject
import java.io.Closeable
import java.io.File
import java.io.IOException
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

internal object TransferText {
    const val capability = "text"
    const val maxBytes = 32 * 1024
    const val maxFrame = 6 * maxBytes + 256

    fun isValid(text: String?): Boolean = text != null && text.length <= maxBytes && text.isNotBlank() &&
        Charsets.UTF_8.newEncoder().canEncode(text) && text.toByteArray(Charsets.UTF_8).size <= maxBytes

    fun webLink(text: String): Uri? {
        val value = text.trim()
        if (value.any { it.isWhitespace() || it.isISOControl() || it == '\\' }) return null
        val link = Uri.parse(value)
        return link.takeIf { (it.scheme.equals("http", true) || it.scheme.equals("https", true)) &&
            !it.host.isNullOrEmpty() && it.userInfo.isNullOrEmpty() }
    }
}

internal data class TextTransferRecord(val id: UUID, val peer: String, val peerName: String?, val incoming: Boolean,
    val time: Long, val text: String, val phase: TransferPhase) {
    val active: Boolean get() = phase == TransferPhase.WaitingForReceiver
}

internal class TextLink(val peer: String, val association: String, val peerName: String?,
    val receivePermission: () -> Boolean?, val write: (Packet) -> Unit, val close: () -> Unit)

internal class TextTransfers(private val directory: File) : Closeable {
    private data class Key(val peer: String, val association: String, val id: UUID, val incoming: Boolean)

    private data class Receipt(val key: Key, val peerName: String?, val time: Long, val text: String?, val phase: TransferPhase) {
        val pending: Boolean get() = phase == TransferPhase.WaitingForReceiver

        fun json() = JSONObject().put("id", key.id.toString()).put("peer", key.peer).put("association", key.association)
            .put("incoming", key.incoming).put("peerName", peerName).put("time", time).put("text", text).put("phase", phase.name)

        companion object {
            fun read(json: JSONObject) = with(json) {
                Receipt(Key(getString("peer"), getString("association"), UUID.fromString(getString("id")), getBoolean("incoming")),
                    optString("peerName").ifEmpty { null }, getLong("time"), if (has("text")) getString("text") else null,
                    TransferPhase.valueOf(getString("phase")))
            }
        }
    }

    private val commands = ThreadPoolExecutor(1, 1, 0L, TimeUnit.MILLISECONDS, ArrayBlockingQueue(64))
    private val receipts = mutableMapOf<Key, Receipt>()
    private val links = mutableMapOf<String, TextLink>()
    private val offered = mutableMapOf<String, UUID>()
    private val listeners = CopyOnWriteArrayList<() -> Unit>()
    @Volatile var snapshot: List<TextTransferRecord> = emptyList()
        private set

    init { load(); publish() }

    fun addListener(listener: () -> Unit) { listeners.add(listener) }
    fun removeListener(listener: () -> Unit) { listeners.remove(listener) }

    fun send(peer: String, association: String, name: String?, text: String): UUID? {
        if (!TransferText.isValid(text)) return null
        val id = UUID.randomUUID()
        val key = Key(peer, association, id, false)
        return if (post {
            val queued = Receipt(key, name, System.currentTimeMillis(), text, TransferPhase.WaitingForReceiver)
            val receipt = if (save(queued)) queued else queued.copy(phase = TransferPhase.Failed)
            receipts[key] = receipt
            publish()
            if (receipt.pending) links[peer]?.let(::offer)
        }) id else null
    }

    fun attach(link: TextLink): Boolean = post {
        if (link.receivePermission() == null) return@post
        links[link.peer] = link
        offered.remove(link.peer)
        offer(link)
    }

    fun detach(link: TextLink) { post {
        if (links[link.peer] !== link) return@post
        links.remove(link.peer)
        offered.remove(link.peer)
    } }

    fun forget(peer: String, association: String) { post {
        for (receipt in receipts.values.filter { it.key.peer == peer && it.key.association == association && it.pending }) {
            val canceled = receipt.copy(phase = TransferPhase.Canceled)
            save(canceled)
            receipts[canceled.key] = canceled
        }
        publish()
    } }

    fun onPacket(link: TextLink, packet: Packet) {
        if (!post { handle(link, packet) }) link.close()
    }

    fun deleteRecord(record: TextTransferRecord): CompletableFuture<Boolean> = hide { key ->
        key.id == record.id && key.peer == record.peer && key.incoming == record.incoming
    }

    fun clearHistory(): CompletableFuture<Boolean> = hide { true }

    private fun hide(select: (Key) -> Boolean): CompletableFuture<Boolean> {
        val result = CompletableFuture<Boolean>()
        if (!post {
            var saved = true
            for (receipt in receipts.values.filter { !it.pending && it.text != null && select(it.key) }) {
                val hidden = receipt.copy(text = null, peerName = null)
                if (save(hidden)) receipts[hidden.key] = hidden else saved = false
            }
            publish()
            result.complete(saved)
        }) result.complete(false)
        return result
    }

    private fun post(command: () -> Unit): Boolean = try { commands.execute(command); true }
    catch (_: RejectedExecutionException) { false }

    private fun offer(link: TextLink) {
        if (link.receivePermission() == null || link.peer in offered) return
        val next = receipts.values.asSequence().filter { it.pending && it.key.peer == link.peer && it.key.association == link.association }
            .minByOrNull { it.time } ?: return
        offered[link.peer] = next.key.id
        write(link, Packet("text", id = next.key.id.toString(), value = next.text))
    }

    private fun handle(link: TextLink, packet: Packet) {
        if (links[link.peer] !== link) return
        val allowed = link.receivePermission() ?: return
        val encodedId = packet.id ?: run { link.close(); return }
        val id = try { UUID.fromString(encodedId) } catch (_: IllegalArgumentException) { null }
        if (id == null || !id.toString().equals(encodedId, true) || id == UUID(0, 0)) { link.close(); return }
        if (packet.t == "text") {
            if (!TransferText.isValid(packet.value)) { link.close(); return }
            val key = Key(link.peer, link.association, id, true)
            if (allowed && key !in receipts) {
                val receipt = Receipt(key, link.peerName, System.currentTimeMillis(), packet.value, TransferPhase.Completed)
                if (!save(receipt)) { link.close(); return }
                receipts[key] = receipt
                publish()
            }
            write(link, Packet("textAck", id = id.toString(), allow = allowed))
            return
        }
        val accepted = packet.allow ?: run { link.close(); return }
        if (offered[link.peer] != id) return
        val pending = receipts[Key(link.peer, link.association, id, false)]?.takeIf { it.pending } ?: return
        val completed = pending.copy(phase = if (accepted) TransferPhase.Completed else TransferPhase.Rejected)
        if (!save(completed)) { link.close(); return }
        receipts[completed.key] = completed
        offered.remove(link.peer)
        publish()
        offer(link)
    }

    private fun write(link: TextLink, packet: Packet) {
        try { link.write(packet) } catch (_: IOException) { link.close() }
    }

    private fun path(key: Key): File = File(directory, "${if (key.incoming) "in" else "out"}-${key.peer}-${key.association}-${key.id}.json")

    private fun save(receipt: Receipt): Boolean = try {
        val atomic = AtomicFile(path(receipt.key))
        val output = atomic.startWrite()
        try {
            output.write(receipt.json().toString().toByteArray(Charsets.UTF_8))
            output.fd.sync()
            atomic.finishWrite(output)
        } catch (error: Exception) { atomic.failWrite(output); throw error }
        true
    } catch (_: Exception) { false }

    private fun load() {
        val files = directory.listFiles { file -> file.isFile && file.extension == "json" } ?: return
        for (file in files) {
            try {
                val receipt = AtomicFile(file).openRead().bufferedReader().use { Receipt.read(JSONObject(it.readText())) }
                val key = receipt.key
                if (LanWire.isId(key.peer) && LanWire.isId(key.association) && path(key) == file &&
                    (receipt.text?.let(TransferText::isValid) ?: !receipt.pending)) receipts[key] = receipt
            } catch (_: Exception) { }
        }
    }

    private fun publish() {
        snapshot = receipts.values.mapNotNull { receipt ->
            val text = receipt.text ?: return@mapNotNull null
            val key = receipt.key
            TextTransferRecord(key.id, key.peer, receipt.peerName, key.incoming, receipt.time, text, receipt.phase)
        }.sortedByDescending { it.time }
        listeners.forEach { it() }
    }

    override fun close() { commands.shutdown() }
}
