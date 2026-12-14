package com.localbridge.app.connection

import android.content.ClipData
import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.SystemClock
import android.provider.MediaStore
import android.util.Base64
import com.localbridge.app.SharedContent
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.File
import java.io.InputStream
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.TimeUnit

internal fun verifyFileReconnect(context: Context, prefix: String) {
    val root = File(context.cacheDir, "$prefix-link")
    val received = File(root, "received")
    check(received.mkdirs())
    try {
        val storage = AndroidReceiveStorage(context, localTargets = { received }, sharedFolderName = prefix)
        FileTransfers(File(root, "transfers"), storage).use { transfers ->
            val sent = ConcurrentLinkedQueue<FileFrame>()
            val peer = "a".repeat(64)
            val association = "b".repeat(64)
            val permission = DevicePermissions(autoReceive = true)
            var calls = 0
            val stale = FileLink(peer, association, "File Interop", { if (++calls <= 3) permission else null }, { sent.add(it) }, {})
            val content = byteArrayOf(1, 4, 9)
            val hash = LanWire.hex(MessageDigest.getInstance("SHA-256").digest(content))
            val id = UUID.randomUUID()
            val offer = FileFrame(FileCommand.Offer, id, FileManifest.encode(listOf(TransferEntry(-1, "reconnect.bin", content.size.toLong(), hash))))

            transfers.attach(stale)
            transfers.onFrame(stale, offer)
            val waiting = await(4_000) { transfers.snapshot.firstOrNull { it.id == id } }
            check(waiting.phase == TransferPhase.Reconnecting && sent.none { it.command == FileCommand.Rejected })

            val replacement = FileLink(peer, association, "File Interop", { permission }, { sent.add(it) }, {})
            transfers.attach(replacement)
            transfers.onFrame(replacement, offer)
            val request = await(4_000) { sent.firstOrNull { it.id == id && it.command == FileCommand.Request } }
            val data = FileFrame.withCursor(FileCommand.Data, id, request.cursor, content.size)
            content.copyInto(data.body, FileFrame.cursorSize)
            transfers.onFrame(replacement, data)
            await(4_000) { transfers.snapshot.firstOrNull { it.id == id && it.phase == TransferPhase.Completed } }
            check(File(received, "reconnect.bin").readBytes().contentEquals(content))

            val denied = FileLink(peer, association, "File Interop", { permission.copy(files = false) }, { sent.add(it) }, {})
            val deniedId = UUID.randomUUID()
            transfers.attach(denied)
            transfers.onFrame(denied, offer.copy(id = deniedId))
            await(4_000) { sent.firstOrNull { it.id == deniedId && it.command == FileCommand.Rejected } }
            check(transfers.snapshot.none { it.id == deniedId })
        }
    } finally { root.deleteRecursively() }
}

internal fun runFileInterop(
    context: Context, prefix: String, windows: String,
    phone: (String, AndroidReceiveStorage) -> LanBridge, pair: (LanBridge) -> Unit, step: (String) -> Unit,
    includeHistory: Boolean, includeSystem: Boolean,
): String {
    val pixel = Base64.decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j9ZkAAAAASUVORK5CYII=", Base64.DEFAULT)
    val AndroidPhoto = "封面.png"
    FixtureDestinations(context, prefix).use { destinations ->
        step("file pairing, capability and manual confirmation")
        destinations.putPhoto("desktop.png", "original Android image".toByteArray())
        val a = phone("a", destinations.storage).also(pair)
        val b = phone("b", destinations.storage).also(pair)
        check(b.setPermissions(windows, DevicePermissions(files = false, text = !includeHistory)))
        val large = await { incoming(a, "resume.bin", TransferPhase.AwaitingApproval) }
        check(large.items == 5 && destinations.get(false, "resume.bin") == null)

        step("file mixed classification and duplex transfer")
        val mixed = checkNotNull(a.sendFiles(windows) { listOf(
            file(AndroidPhoto, pixel), file("same.txt", "identical fixture"),
            TransferSource("项目", children = { listOf(
                TransferSource("内部", children = { listOf(file("内嵌.png", pixel)) }),
                TransferSource("空文件夹", children = { emptyList() }), file("空白.txt", ""),
            ) }),
        ) })
        await { outgoing(a, mixed, TransferPhase.Completed) }
        check(a.files.approve(large.id, true))

        step("file pause and reconnect from persisted partial offset")
        await(18_000) { a.files.snapshot.find { it.id == large.id && it.phase == TransferPhase.Transferring && it.bytes in 1 until it.total } }
        check(a.files.pause(large.id))
        await { incoming(a, "resume.bin", TransferPhase.Paused) }
        val part = File(context.noBackupFilesDir, "$prefix-a.json-transfers/in-${large.id.toString().replace("-", "")}/0.part")
        val partial = part.length()
        val expectedSize = 48L * 1024 * 1024
        check(partial in 1 until expectedSize)
        a.close()
        SystemClock.sleep(600)
        var restored = phone("a", destinations.storage)
        check(restored.id == a.id)
        check(await { incoming(restored, "resume.bin", TransferPhase.Paused) }.id == large.id && part.length() >= partial)
        await { restored.snapshot.devices.singleOrNull()?.takeIf { it.online } }
        check(restored.files.resume(large.id))
        await(45_000) { incoming(restored, "resume.bin", TransferPhase.Completed) }
        val digest = MessageDigest.getInstance("SHA-256")
        val block = ByteArray(FileFrame.chunkSize) { (it % 251).toByte() }
        repeat(192) { digest.update(block) }
        check(destinations.get(false, "resume.bin")?.use { FileTransferStorage.copyAndHash(it) } == LanWire.hex(digest.digest()))
        check(destinations.get(true, "desktop.png")?.use { it.readBytes().decodeToString() } == "original Android image")
        check(destinations.get(true, "desktop (1).png")?.use { it.readBytes().contentEquals(pixel) } == true)
        check(destinations.get(false, "Desktop folder/inside.txt")?.use { it.readBytes().decodeToString() } == "nested Windows fixture")
        check(destinations.containsFolder("Desktop folder/empty"))

        step("file reverse direction start and progress")
        val reverse = checkNotNull(restored.sendFiles(windows) { listOf(TransferSource("phone-resume.bin", open = ::reverseFixture)) })
        val progress = await(18_000) {
            outgoing(restored, reverse, TransferPhase.Transferring)?.takeIf { it.bytes in 1 until it.total }
        }
        step("file reverse direction pause")
        check(progress.total == expectedSize && restored.files.pause(reverse))
        await { outgoing(restored, reverse, TransferPhase.Paused) }
        step("file reverse direction reconnect")
        restored.close()
        SystemClock.sleep(600)
        restored = phone("a", destinations.storage)
        await { restored.snapshot.devices.singleOrNull()?.takeIf { it.online } }
        await { outgoing(restored, reverse, TransferPhase.Paused) }
        step("file reverse direction resume and completion")
        check(restored.files.resume(reverse))
        val reverseFinal = await(45_000) {
            val batch = restored.files.snapshot.firstOrNull { !it.incoming && it.id == reverse }
            step("file reverse direction resume (${batch?.phase}, ${batch?.bytes}/${batch?.total})")
            batch?.takeIf { it.phase == TransferPhase.Completed }
        }
        check(reverseFinal.total == expectedSize)

        step("file manual approval, unavailable target and one-time directory")
        val manual = checkNotNull(b.sendFiles(windows) { listOf(file("manual.txt", "manual fixture")) })
        await { outgoing(b, manual, TransferPhase.RemoteDirectoryUnavailable) ?: outgoing(b, manual, TransferPhase.Completed) }
        await { outgoing(b, manual, TransferPhase.Completed) }

        step("file hash mismatch leaves no Android file")
        val integrity = await { incoming(restored, "integrity.txt", TransferPhase.AwaitingApproval) }
        SystemClock.sleep(600)
        check(restored.files.approve(integrity.id, true))
        await { incoming(restored, "integrity.txt", TransferPhase.Failed) }
        check(destinations.get(false, "integrity.txt") == null && destinations.get(false, "denied.txt") == null)
        check(b.files.snapshot.none { it.incoming && it.name == "denied.txt" })

        step("enable Android automatic reception")
        check(restored.setPermissions(windows, DevicePermissions(autoReceive = true)))
        val enabled = checkNotNull(restored.sendFiles(windows) { listOf(file("enable.txt", "ready for auto receive")) })
        await { outgoing(restored, enabled, TransferPhase.Completed) }
        step("receive Windows file without approval")
        await {
            check(incoming(restored, "auto-win.txt", TransferPhase.AwaitingApproval) == null)
            incoming(restored, "auto-win.txt", TransferPhase.Completed)
        }
        check(destinations.get(false, "auto-win.txt")?.use { it.readBytes().decodeToString() } == "automatically received")
        step("cancel an incoming batch before Windows accepts it")
        val cancel = checkNotNull(b.sendFiles(windows) { listOf(file("cancel.txt", "discard")) })
        await { outgoing(b, cancel, TransferPhase.WaitingForReceiver)?.takeIf { it.items == 1 } }
        SystemClock.sleep(350)
        check(b.files.cancel(cancel))
        await { outgoing(b, cancel, TransferPhase.Canceled) }
        SystemClock.sleep(300)
        val files = "MIXED_PATHS DUPLICATE_NAMES MANUAL_APPROVAL PER_DEVICE_AUTO BIDIRECTIONAL_PAUSE_RESTART_RESUME SHA256 CANCEL PASS"
        if (includeSystem) return "$files; ${verifySystem(context, prefix, windows, restored, phone, destinations, step)}"
        if (!includeHistory) return files
        verifyHistory(context, prefix, windows, restored, b, phone, destinations, pixel, step)
        return "$files; ANDROID TEXT_LINK_PERMISSIONS PASS; ANDROID HISTORY_ACTUAL_URIS_RESEND_CLEAR_REOPEN_LEGACY PASS"
    }
}

private fun verifySystem(context: Context, prefix: String, windows: String, active: LanBridge,
    phone: (String, AndroidReceiveStorage) -> LanBridge, destinations: FixtureDestinations, step: (String) -> Unit): String {
    step("uninterrupted bidirectional throughput")
    val sizeMiB = 48
    val expectedSize = sizeMiB * 1024L * 1024
    val digest = MessageDigest.getInstance("SHA-256")
    val block = ByteArray(FileFrame.chunkSize) { (it % 251).toByte() }
    repeat((expectedSize / block.size).toInt()) { digest.update(block) }
    val expected = LanWire.hex(digest.digest())
    fun verify(name: String) = check(destinations.get(false, name)?.use { FileTransferStorage.copyAndHash(it) } == expected)
    await(55_000) { incoming(active, "throughput-windows.bin", TransferPhase.Completed) }
    verify("throughput-windows.bin")
    val start = SystemClock.elapsedRealtime()
    val profile = checkNotNull(active.sendFiles(windows) { listOf(TransferSource("throughput-android.bin", open = ::reverseFixture)) })
    await(55_000) { outgoing(active, profile, TransferPhase.Completed) }
    val seconds = (SystemClock.elapsedRealtime() - start) / 1000.0

    step("automatic file resume from a partial offset")
    val interrupted = await(35_000) { active.files.snapshot.firstOrNull { it.incoming && it.name == "reconnect-live.bin" &&
        it.phase == TransferPhase.Transferring && it.bytes in 1 until it.total } }
    active.close()
    val id = interrupted.id.toString().replace("-", "")
    val part = File(context.noBackupFilesDir, "$prefix-a.json-transfers/in-$id/0.part")
    check(part.length() in 1 until expectedSize)
    SystemClock.sleep(850)
    val restored = phone("a", destinations.storage)
    check(restored.id == active.id)
    check(await(55_000) { incoming(restored, "reconnect-live.bin", TransferPhase.Completed) }.id == interrupted.id)
    verify("reconnect-live.bin")

    step("Android receive directory blocks and retries")
    destinations.blockFiles(true)
    try {
        checkNotNull(restored.sendFiles(windows) { listOf(file("directory-ready.txt", "ready")) })
        val blocked = await { incoming(restored, "directory-retry.txt", TransferPhase.DirectoryUnavailable) }
        check(destinations.get(false, "directory-retry.txt") == null)
        await { restored.texts.snapshot.firstOrNull { it.incoming && it.text == "Directory fault observed" } }
        step("share grants and single dispatch during directory failure")
        val uri = Uri.parse("content://example.test/shared")
        val fileShare = Intent(Intent.ACTION_SEND).putExtra(Intent.EXTRA_STREAM, uri)
        fileShare.clipData = ClipData.newRawUri("fixture", uri)
        check(SharedContent.fromIntent(fileShare) == SharedContent.Unsupported)
        fileShare.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        check((SharedContent.fromIntent(fileShare) as SharedContent.Files).uris == listOf(uri))
        fileShare.putExtra(Intent.EXTRA_STREAM, Uri.parse("content://example.test/other"))
        check(SharedContent.fromIntent(fileShare) == SharedContent.Unsupported)
        val share = checkNotNull(SharedContent.fromIntent(Intent(Intent.ACTION_SEND)
            .putExtra(Intent.EXTRA_TEXT, "Synthetic Android share")))
        val sent = checkNotNull(share.send(restored, windows))
        check(share.send(restored, windows) == null)
        await { text(restored, sent, TransferPhase.Completed) }
        destinations.blockFiles(false)
        check(restored.files.resume(blocked.id))
        await { incoming(restored, "directory-retry.txt", TransferPhase.Completed) }
        check(destinations.get(false, "directory-retry.txt")?.use { it.readBytes().decodeToString() } == "directory fault fixture")
    } finally { destinations.blockFiles(false) }
    val performance = "%.2f s %.2f MiB/s".format(java.util.Locale.ROOT, seconds, sizeMiB / seconds)
    return "ANDROID THROUGHPUT $sizeMiB MiB $performance; ANDROID AUTOMATIC_RESUME SHA256 DIRECTORY_RETRY SHARE_GRANTS SINGLE_DISPATCH PASS"
}

private fun verifyHistory(context: Context, prefix: String, windows: String, a: LanBridge, b: LanBridge,
    phone: (String, AndroidReceiveStorage) -> LanBridge, destinations: FixtureDestinations, pixel: ByteArray, step: (String) -> Unit) {
    step("bidirectional text, links and device permissions")
    for (bridge in listOf(a, b)) await { bridge.snapshot.devices.singleOrNull()?.takeIf { it.textReady } }
    val androidText = "手机第一行\n\n" + "桥".repeat(2500)
    val windowsText = "电脑第一行\n\n" + "桥".repeat(2500)
    val androidLink = "https://example.test/android?source=interop#history"
    val windowsLink = "https://example.test/windows?source=interop#history"
    check(a.sendText(windows, " \n ") == null && a.sendText(windows, "x".repeat(TransferText.maxBytes + 1)) == null)
    check(TransferText.webLink("intent://fixture") == null)
    val sentText = checkNotNull(a.sendText(windows, androidText))
    val sentLink = checkNotNull(a.sendText(windows, androidLink))
    val denied = checkNotNull(b.sendText(windows, "Android synthetic denied text"))
    await { text(a, sentText, TransferPhase.Completed) }
    await { text(a, sentLink, TransferPhase.Completed) }
    await { text(b, denied, TransferPhase.Rejected) }
    await { a.texts.snapshot.firstOrNull { it.incoming && it.text == windowsText } }
    val receivedLink = await { a.texts.snapshot.firstOrNull { it.incoming && it.text == windowsLink } }
    check(TransferText.webLink(receivedLink.text).toString() == windowsLink && b.texts.snapshot.none { it.incoming })

    step("reload Android text records after reconnect")
    a.close()
    SystemClock.sleep(500)
    val restored = phone("a", destinations.storage)
    await { restored.snapshot.devices.singleOrNull()?.takeIf { it.textReady } }
    check(restored.texts.snapshot.count { it.incoming && it.id == receivedLink.id } == 1)
    step("verify Android historical saved URI and bytes")
    val first = restored.files.history.single { it.incoming && it.entries.firstOrNull()?.name == "resume.bin" }
    val photo = checkNotNull(first.places?.get(1))
    check(photo.label?.contains(prefix) == true && photo.directory != null && destinations.read(photo).contentEquals(pixel))
    val saved = restored.files.history.single { it.incoming && it.entries.firstOrNull()?.name == "auto-win.txt" }
    val place = checkNotNull(saved.places?.single())
    check(destinations.read(place).decodeToString() == "automatically received" && saved.peerName == "File Interop Windows")
    step("resend received Android history record to Windows")
    val resent = checkNotNull(restored.resendFiles(saved))
    await {
        check(outgoing(restored, resent, TransferPhase.Failed) == null)
        outgoing(restored, resent, TransferPhase.Completed)
    }
    step("receive Windows history resend without other directory files")
    await {
        val batch = restored.files.snapshot.firstOrNull { it.incoming && it.name == "封面.png" }
        step("receive Windows history resend (${batch?.phase})")
        batch?.takeIf { it.phase == TransferPhase.Completed }
    }
    check(destinations.get(false, "项目/unrelated-fixture.txt") == null)

    step("Android delete, clear and reopen records")
    check(restored.files.deleteRecord(saved.id, true).get(5, TimeUnit.SECONDS))
    check(restored.files.history.none { it.id == saved.id } && destinations.read(place).isNotEmpty())
    check(restored.texts.deleteRecord(receivedLink).get(5, TimeUnit.SECONDS))
    check(restored.texts.snapshot.none { it.id == receivedLink.id })
    check(restored.clearHistory().get(5, TimeUnit.SECONDS))
    check(restored.files.history.isEmpty() && restored.texts.snapshot.isEmpty())
    check(destinations.read(place).decodeToString() == "automatically received" && destinations.read(photo).contentEquals(pixel))
    FileTransfers(File(context.noBackupFilesDir, "$prefix-a.json-transfers"), destinations.storage).use { reloaded ->
        check(reloaded.history.isEmpty())
    }
    TextTransfers(File(context.noBackupFilesDir, "$prefix-a.json-texts")).use { reloaded -> check(reloaded.snapshot.isEmpty()) }

    step("Android module 05 journal compatibility")
    val legacy = File(context.cacheDir, "$prefix-legacy")
    try {
        val id = UUID.randomUUID()
        val folder = File(legacy, "in-${id.toString().replace("-", "")}")
        check(folder.mkdirs())
        File(folder, "state.json").writeText(JSONObject().put("id", id.toString()).put("peer", windows)
            .put("association", "a".repeat(64)).put("incoming", true)
            .put("created", System.currentTimeMillis() - TimeUnit.DAYS.toMillis(8))
            .put("entries", FileManifest.toJson(saved.entries)).put("approved", true).put("paused", false)
            .put("result", "Completed").put("location", saved.location).toString())
        FileTransfers(legacy, destinations.storage).use { old ->
            val record = old.history.single()
            check(record.id == id && record.location == saved.location && !record.canResend)
        }
    } finally { legacy.deleteRecursively() }
}

private fun text(bridge: LanBridge, id: UUID, phase: TransferPhase) = bridge.texts.snapshot
    .firstOrNull { !it.incoming && it.id == id && it.phase == phase }

private fun file(name: String, content: String) = file(name, content.toByteArray())
private fun file(name: String, content: ByteArray) = TransferSource(name, open = { ByteArrayInputStream(content) })

private fun reverseFixture(): InputStream = object : InputStream() {
    private val block = ByteArray(FileFrame.chunkSize) { (250 - it % 251).toByte() }
    private var cursor = 0
    private val limit = block.size * 192

    override fun read(): Int = if (cursor == limit) -1 else block[(cursor++) % block.size].toInt() and 255

    override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
        if (cursor == limit) return -1
        val index = cursor % block.size
        val copied = minOf(length, block.size - index, limit - cursor)
        block.copyInto(buffer, offset, index, index + copied)
        cursor += copied
        return copied
    }
}

private fun incoming(bridge: LanBridge, name: String, phase: TransferPhase) = bridge.files.snapshot
    .firstOrNull { it.incoming && it.name == name && it.phase == phase }

private fun outgoing(bridge: LanBridge, id: UUID, phase: TransferPhase) = bridge.files.snapshot
    .firstOrNull { !it.incoming && it.id == id && it.phase == phase }

private fun <T : Any> await(timeout: Long = 22_000, find: () -> T?): T {
    val end = SystemClock.elapsedRealtime() + timeout
    while (SystemClock.elapsedRealtime() < end) {
        find()?.let { return it }
        SystemClock.sleep(18)
    }
    error("Expected file fixture state was not observed")
}

private class FixtureDestinations(private val context: Context, private val prefix: String) : AutoCloseable {
    private val resolver = context.contentResolver
    private val fallback = File(context.cacheDir, prefix)
    private val useMedia = Build.VERSION.SDK_INT >= 29
    val storage = AndroidReceiveStorage(context,
        localTargets = if (useMedia) null else { photos -> File(fallback, if (photos) "photos" else "files") },
        sharedFolderName = prefix)

    fun blockFiles(blocked: Boolean) {
        val settings = context.getSharedPreferences("$prefix-receive", Context.MODE_PRIVATE)
        val value = if (blocked) "content://com.localbridge.fixture.unavailable/tree/missing" else null
        check(settings.edit().putString("fileFolder", value).commit())
    }

    fun get(photos: Boolean, relative: String) = if (useMedia) {
        val path = mediaPath(photos) + relative.substringBeforeLast('/', "").let { if (it.isEmpty()) "" else "$it/" }
        val args = arrayOf(path, relative.substringAfterLast('/'))
        val uri = find(photos, "relative_path = ? AND _display_name = ?", args).singleOrNull()
        uri?.let(resolver::openInputStream)
    } else {
        File(fallback, "${if (photos) "photos" else "files"}/$relative").takeIf { it.exists() }?.inputStream()
    }

    fun read(place: FilePlace): ByteArray {
        val item = checkNotNull(place.item)
        return if (item.startsWith('/')) File(item).readBytes()
        else checkNotNull(resolver.openInputStream(Uri.parse(item))).use { it.readBytes() }
    }

    fun putPhoto(name: String, bytes: ByteArray) {
        if (useMedia) {
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.DISPLAY_NAME, name)
                put(MediaStore.MediaColumns.RELATIVE_PATH, mediaPath(true))
                put(MediaStore.MediaColumns.MIME_TYPE, "image/png")
            }
            val uri = checkNotNull(resolver.insert(collection(true), values))
            checkNotNull(resolver.openOutputStream(uri)).use { it.write(bytes) }
        } else {
            val path = File(fallback, "photos/$name")
            check(path.parentFile?.mkdirs() == true)
            path.writeBytes(bytes)
        }
    }

    @Suppress("DEPRECATION")
    fun containsFolder(relative: String) = if (useMedia) File(Environment.getExternalStorageDirectory(), mediaPath(false) + relative).isDirectory
        else File(fallback, "files/$relative").isDirectory

    private fun collection(photos: Boolean) = if (photos) MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
        else MediaStore.Downloads.EXTERNAL_CONTENT_URI
    private fun mediaPath(photos: Boolean) = "${if (photos) Environment.DIRECTORY_PICTURES else Environment.DIRECTORY_DOWNLOADS}/$prefix/"

    private fun find(photos: Boolean, selection: String, args: Array<String>): List<Uri> {
        val collection = collection(photos)
        return checkNotNull(resolver.query(collection, arrayOf(MediaStore.MediaColumns._ID), selection, args, null)).use {
            buildList { while (it.moveToNext()) add(ContentUris.withAppendedId(collection, it.getLong(0))) }
        }
    }

    override fun close() {
        if (useMedia) for (photos in listOf(true, false)) {
            find(photos, "relative_path LIKE ?", arrayOf(mediaPath(photos) + "%")).forEach { resolver.delete(it, null, null) }
        } else fallback.deleteRecursively()
    }
}
