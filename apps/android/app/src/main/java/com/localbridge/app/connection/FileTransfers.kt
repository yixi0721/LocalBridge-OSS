package com.localbridge.app.connection

import android.net.Uri
import android.os.SystemClock
import android.util.AtomicFile
import org.json.JSONArray
import org.json.JSONObject
import java.io.Closeable
import java.io.File
import java.io.IOException
import java.io.RandomAccessFile
import java.net.ProtocolException
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.Semaphore
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

internal enum class TransferPhase {
    Preparing, Queued, Reconnecting, AwaitingApproval, WaitingForReceiver, Transferring, Paused, RemotePaused,
    DirectoryUnavailable, RemoteDirectoryUnavailable, Saving, Completed, Rejected, Canceled, Failed,
}

internal data class FileTransferView(
    val id: UUID, val peer: String, val incoming: Boolean, val name: String, val items: Int,
    val bytes: Long, val total: Long, val bytesPerSecond: Double, val phase: TransferPhase, val location: String?,
)

internal data class FileTransferRecord(
    val id: UUID, val peer: String, val peerName: String?, val incoming: Boolean, val time: Long,
    val phase: TransferPhase, val size: Long, val location: String?, val entries: List<TransferEntry>,
    val places: List<FilePlace?>?,
) {
    val canResend: Boolean get() = places?.size == entries.size && entries.isNotEmpty() &&
        entries.indices.all { entries[it].isDirectory || places?.get(it)?.item != null }
}

internal class FileLink(
    val peer: String, val association: String, val peerName: String?, val permissions: () -> DevicePermissions?,
    val write: (FileFrame) -> Unit, val close: () -> Unit,
)

internal class FileTransfers(private val directory: File, val storage: AndroidReceiveStorage) : Closeable {
    private data class Journal(
        val id: UUID, val peer: String, val association: String, val incoming: Boolean, val created: Long,
        val entries: List<TransferEntry>, val approved: Boolean = false, val paused: Boolean = false,
        val temporary: String? = null, val result: TransferPhase? = null, val location: String? = null,
        val abortAcknowledged: Boolean = false, val peerName: String? = null, val finished: Long? = null,
        val places: List<FilePlace?>? = null, val historyHidden: Boolean = false,
    ) {
        fun json() = JSONObject().put("id", id.toString()).put("peer", peer).put("association", association)
            .put("incoming", incoming).put("created", created).put("entries", FileManifest.toJson(entries))
            .put("approved", approved).put("paused", paused).put("temporary", temporary).put("result", result?.name)
            .put("location", location).put("abortAcknowledged", abortAcknowledged)
            .put("peerName", peerName).put("finished", finished).put("historyHidden", historyHidden)
            .put("places", places?.let { entries -> JSONArray().apply { for (place in entries) {
                put(place?.let { JSONObject().put("item", it.item).put("directory", it.directory).put("label", it.label) })
            } } })

        companion object {
            fun read(json: JSONObject) = with(json) {
                Journal(UUID.fromString(getString("id")), getString("peer"), getString("association"), getBoolean("incoming"),
                    getLong("created"), FileManifest.fromJson(getJSONArray("entries")), getBoolean("approved"), getBoolean("paused"),
                    optString("temporary").ifEmpty { null }, optString("result").ifEmpty { null }?.let(TransferPhase::valueOf),
                    optString("location").ifEmpty { null }, optBoolean("abortAcknowledged"),
                    optString("peerName").ifEmpty { null }, if (has("finished")) getLong("finished") else null,
                    optJSONArray("places")?.let { array -> List(array.length()) { index ->
                        array.optJSONObject(index)?.let { place -> FilePlace(place.optString("item").ifEmpty { null },
                            place.optString("directory").ifEmpty { null }, place.optString("label").ifEmpty { null }) }
                    } }, optBoolean("historyHidden"))
            }
        }
    }

    private class Work {
        @Volatile var thread: Thread? = null
        @Volatile var canceled = false
        fun cancel() { canceled = true; thread?.interrupt() }
    }

    private class Job(var state: Journal, val directory: File, var phase: TransferPhase) {
        var offsets = offsetsFor(state.entries)
        val total: Long get() = offsets.last()
        var bytes = 0L
        var index = 0
        var sampleTime = 0L
        var sampleBytes = 0L
        var speed = 0.0
        var outstanding: FileCursor? = null
        var targets: Array<AndroidReceiveStorage.Folder?>? = null
        var work: Work? = null
        var senderPaused = false
        var offeredOn: FileLink? = null
    }

    private val commands = ThreadPoolExecutor(1, 1, 0L, TimeUnit.MILLISECONDS, ArrayBlockingQueue(64))
    private val workers = Executors.newCachedThreadPool()
    private val saving = Semaphore(1)
    private val jobs = mutableMapOf<Pair<UUID, Boolean>, Job>()
    private val links = mutableMapOf<String, FileLink>()
    private val listeners = CopyOnWriteArrayList<() -> Unit>()
    private var lastUpdate = 0L
    @Volatile var snapshot: List<FileTransferView> = emptyList()
        private set
    @Volatile var history: List<FileTransferRecord> = emptyList()
        private set

    init { load(); publishHistory(); publish() }

    fun addListener(listener: () -> Unit) { listeners.add(listener) }
    fun removeListener(listener: () -> Unit) { listeners.remove(listener) }

    fun send(peer: String, association: String, peerName: String?, sources: () -> List<TransferSource>): UUID? =
        queue(peer, association, peerName) { FileTransferStorage.stage(it, sources()) }

    fun resend(id: UUID, incoming: Boolean, peer: String, association: String, peerName: String?): UUID? {
        val record = history.firstOrNull { it.id == id && it.incoming == incoming && it.peer == peer && it.canResend } ?: return null
        return queue(peer, association, peerName) { storage.restage(it, record) }
    }

    private fun queue(peer: String, association: String, peerName: String?, stage: (File) -> StagedFiles): UUID? {
        val id = UUID.randomUUID()
        return if (post { stage(id, peer, association, peerName, stage) }) id else null
    }

    fun deleteRecord(id: UUID, incoming: Boolean): CompletableFuture<Boolean> =
        hideHistory { it.state.id == id && it.state.incoming == incoming }

    fun clearHistory(): CompletableFuture<Boolean> = hideHistory { true }

    private fun hideHistory(select: (Job) -> Boolean): CompletableFuture<Boolean> {
        val result = CompletableFuture<Boolean>()
        if (!post {
            var saved = true
            for (job in jobs.values.filter { it.state.result != null && !it.state.historyHidden && select(it) }) {
                if (!update(job, job.state.copy(historyHidden = true, entries = emptyList(), location = null,
                        places = null, peerName = null, temporary = null))) saved = false
            }
            publishHistory()
            publish()
            result.complete(saved)
        }) result.complete(false)
        return result
    }

    fun approve(id: UUID, accept: Boolean): Boolean = post {
        val job = find(id, true)?.takeIf { it.phase == TransferPhase.AwaitingApproval } ?: return@post
        if (accept && link(job)?.permissions?.invoke()?.files != false) {
            if (update(job, job.state.copy(approved = true))) advance(job)
        } else complete(job, TransferPhase.Rejected)
    }

    fun pause(id: UUID): Boolean = post {
        val job = activeJob(id) ?: return@post
        if (job.phase != TransferPhase.Transferring && job.phase != TransferPhase.Reconnecting || job.state.incoming && !job.state.approved) return@post
        if (!update(job, job.state.copy(paused = true))) return@post
        phase(job, TransferPhase.Paused)
        send(job, if (job.state.incoming) FileCommand.Paused else FileCommand.SenderPaused)
    }

    fun resume(id: UUID, temporary: Uri? = null): Boolean = post {
        val job = activeJob(id) ?: return@post
        if (job.phase != TransferPhase.Paused && job.phase != TransferPhase.DirectoryUnavailable) return@post
        if (temporary != null && (!job.state.incoming || !storage.grant(temporary))) return@post
        val selected = if (job.phase == TransferPhase.DirectoryUnavailable) temporary?.toString() else temporary?.toString() ?: job.state.temporary
        if (!update(job, job.state.copy(paused = false, temporary = selected))) return@post
        if (job.state.incoming) { job.targets = null; advance(job) } else { job.offeredOn = null; offer(job) }
    }

    fun cancel(id: UUID): Boolean = post { activeJob(id)?.let { complete(it, TransferPhase.Canceled) } }

    fun attach(link: FileLink) { post {
        if (link.permissions() == null) return@post
        links[link.peer]?.let(::disconnect)
        links[link.peer] = link
        for (job in linkJobs(link).filterNot { it.state.incoming }) {
            if (job.state.result == TransferPhase.Canceled && !job.state.abortAcknowledged) send(job, FileCommand.Abort)
            else if (job.state.result == null && job.work == null) offer(job)
        }
    } }

    fun detach(link: FileLink) { post { disconnect(link) } }

    fun onFrame(link: FileLink, frame: FileFrame) {
        if (!post { handle(link, frame) }) link.close()
    }

    fun denyIncoming(peer: String) { post {
        jobs.values.filter { it.state.peer == peer && it.state.incoming && it.state.result == null }
            .forEach { complete(it, TransferPhase.Rejected) }
    } }

    fun forget(peer: String, association: String) { post {
        jobs.values.filter { it.state.peer == peer && it.state.association == association && it.state.result == null }
            .forEach { complete(it, TransferPhase.Canceled, acknowledge = true) }
    } }

    private fun post(command: () -> Unit): Boolean = try { commands.execute(command); true }
    catch (_: RejectedExecutionException) { false }

    private fun stage(id: UUID, peer: String, association: String, peerName: String?, stage: (File) -> StagedFiles) {
        val state = Journal(id, peer, association, false, System.currentTimeMillis(), emptyList(), peerName = peerName)
        val job = Job(state, jobDirectory(state), TransferPhase.Preparing)
        jobs[id to false] = job
        publish()
        work(job, {
            if (!job.directory.mkdirs() && !job.directory.isDirectory) throw IOException("Transfer storage unavailable")
            stage(job.directory).also { FileManifest.encode(it.entries) }
        }) { files, error ->
            if (error != null || files == null) complete(job, TransferPhase.Failed)
            else {
                job.offsets = offsetsFor(files.entries)
                if (update(job, job.state.copy(entries = files.entries, places = files.places))) offer(job)
            }
        }
    }

    private fun offer(job: Job) {
        if (nextOutgoing(job.state) !== job) { phase(job, TransferPhase.Queued); return }
        if (job.state.paused) { phase(job, TransferPhase.Paused); return }
        val link = link(job) ?: run { phase(job, TransferPhase.Reconnecting); return }
        if (link.permissions() == null) { phase(job, TransferPhase.Reconnecting); return }
        if (job.offeredOn === link) return
        job.offeredOn = link
        send(link, FileFrame(FileCommand.Offer, job.state.id, FileManifest.encode(job.state.entries)))
        phase(job, TransferPhase.WaitingForReceiver)
    }

    private fun handle(link: FileLink, frame: FileFrame) {
        if (links[link.peer] !== link || link.permissions() == null) return
        val incoming = frame.command in senderCommands
        val job = find(frame.id, incoming)
        if (job != null && (job.state.peer != link.peer || job.state.association != link.association)) return
        try {
            if (frame.command == FileCommand.Offer) { receiveOffer(link, frame, job); return }
            if (job == null) {
                if (frame.command == FileCommand.Abort) send(link, FileFrame(FileCommand.Canceled, frame.id))
                return
            }
            val result = job.state.result
            if (result != null) {
                if (frame.command == FileCommand.Abort) send(job, resultCommand(result))
                if (result == TransferPhase.Canceled && frame.command in terminalCommands)
                    update(job, job.state.copy(abortAcknowledged = true))
                return
            }
            if (incoming && frame.command != FileCommand.Abort) {
                val permissions = link.permissions() ?: return
                if (!permissions.files) { complete(job, TransferPhase.Rejected); return }
            }
            when (frame.command) {
                FileCommand.Request -> sendChunk(job, frame)
                FileCommand.Data -> receiveChunk(job, frame)
                FileCommand.Waiting -> phase(job, TransferPhase.WaitingForReceiver)
                FileCommand.Paused -> phase(job, TransferPhase.RemotePaused)
                FileCommand.Blocked -> phase(job, TransferPhase.RemoteDirectoryUnavailable)
                FileCommand.Saving -> { measure(job, job.total); phase(job, TransferPhase.Saving) }
                FileCommand.Done -> complete(job, TransferPhase.Completed)
                FileCommand.Rejected -> complete(job, TransferPhase.Rejected)
                FileCommand.Canceled -> complete(job, TransferPhase.Canceled, acknowledge = true)
                FileCommand.Abort -> complete(job, TransferPhase.Canceled)
                FileCommand.Failed, FileCommand.SenderFailed -> complete(job, TransferPhase.Failed, notify = false)
                FileCommand.SenderPaused -> {
                    job.senderPaused = true
                    job.outstanding = null
                    if (job.state.approved && job.work == null) phase(job, TransferPhase.RemotePaused)
                }
                FileCommand.Offer -> Unit
            }
        } catch (_: Exception) {
            send(link, FileFrame(if (incoming) FileCommand.Failed else FileCommand.SenderFailed, frame.id))
            if (job != null) complete(job, TransferPhase.Failed, notify = false)
        }
    }

    private fun receiveOffer(link: FileLink, frame: FileFrame, existing: Job?) {
        val permissions = link.permissions() ?: return
        if (!permissions.files) {
            if (existing != null && existing.state.result == null) complete(existing, TransferPhase.Rejected)
            else send(link, FileFrame(FileCommand.Rejected, frame.id))
            return
        }
        existing?.state?.result?.let { send(existing, resultCommand(it)); return }
        val manifest = FileManifest.decode(frame.body)
        val job = if (existing == null) {
            if (linkJobs(link).any { it.state.incoming && it.state.result == null }) {
                send(link, FileFrame(FileCommand.Rejected, frame.id))
                return
            }
            val state = Journal(frame.id, link.peer, link.association, true, System.currentTimeMillis(), manifest,
                permissions.autoReceive, peerName = link.peerName)
            Job(state, jobDirectory(state), TransferPhase.AwaitingApproval).also {
                save(it, state)
                jobs[frame.id to true] = it
                if (!state.approved) publish()
            }
        } else {
            if (existing.state.entries != manifest) throw ProtocolException("File manifest changed")
            existing
        }
        job.senderPaused = false
        advance(job)
    }

    private fun advance(job: Job) {
        try { continueIncoming(job) }
        catch (_: IOException) { complete(job, TransferPhase.Failed) }
        catch (_: SecurityException) { complete(job, TransferPhase.Failed) }
    }

    private fun continueIncoming(job: Job) {
        if (!job.state.approved) { phase(job, TransferPhase.AwaitingApproval); send(job, FileCommand.Waiting); return }
        if (job.state.paused) { phase(job, TransferPhase.Paused); send(job, FileCommand.Paused); return }
        if (job.work != null) { send(job, FileCommand.Saving); return }
        val link = link(job)
        val permissions = link?.permissions?.invoke()
        if (permissions?.files == false) { complete(job, TransferPhase.Rejected); return }
        if (job.senderPaused) { phase(job, TransferPhase.RemotePaused); return }
        if (job.targets == null) {
            try { job.targets = storage.prepare(job.state.entries, job.state.temporary) }
            catch (_: Exception) { blocked(job); return }
        }
        if (job.outstanding != null) return

        while (job.index < job.state.entries.size) {
            val entry = job.state.entries[job.index]
            if (!entry.isDirectory) {
                val file = FileTransferStorage.part(job.directory, job.index)
                val offset = file.length()
                if (offset > entry.size) { complete(job, TransferPhase.Failed); return }
                if (entry.size == 0L && !file.exists()) file.createNewFile()
                if (offset < entry.size) {
                    measure(job, job.offsets[job.index] + offset)
                    if (link == null || permissions == null) { phase(job, TransferPhase.Reconnecting); return }
                    val cursor = FileCursor(job.index, offset)
                    job.outstanding = cursor
                    phase(job, TransferPhase.Transferring)
                    send(link, FileFrame.withCursor(FileCommand.Request, job.state.id, cursor))
                    return
                }
            }
            job.index++
        }
        commit(job)
    }

    private fun sendChunk(job: Job, frame: FileFrame) {
        if (job.state.paused) { send(job, FileCommand.SenderPaused); return }
        val cursor = frame.cursor
        val entry = job.state.entries.getOrNull(cursor.index) ?: throw ProtocolException("Invalid file request")
        if (cursor.offset !in 0 until entry.size) throw ProtocolException("Invalid file offset")
        val length = minOf(FileFrame.chunkSize.toLong(), entry.size - cursor.offset).toInt()
        val packet = FileFrame.withCursor(FileCommand.Data, frame.id, cursor, length)
        RandomAccessFile(FileTransferStorage.part(job.directory, cursor.index), "r").use {
            it.seek(cursor.offset)
            it.readFully(packet.body, FileFrame.cursorSize, length)
        }
        measure(job, job.offsets[cursor.index] + cursor.offset)
        phase(job, TransferPhase.Transferring)
        link(job)?.let { send(it, packet) }
    }

    private fun receiveChunk(job: Job, frame: FileFrame) {
        val cursor = frame.cursor
        if (job.outstanding != cursor) return
        val expected = minOf(FileFrame.chunkSize.toLong(), job.state.entries[cursor.index].size - cursor.offset).toInt()
        if (frame.body.size - FileFrame.cursorSize != expected) throw ProtocolException("Invalid file chunk")
        job.outstanding = null
        RandomAccessFile(FileTransferStorage.part(job.directory, cursor.index), "rw").use {
            if (it.length() != cursor.offset) throw ProtocolException("Invalid file offset")
            it.seek(cursor.offset)
            it.write(frame.body, FileFrame.cursorSize, expected)
        }
        measure(job, job.offsets[cursor.index] + cursor.offset + expected)
        advance(job)
    }

    private fun commit(job: Job) {
        measure(job, job.total)
        phase(job, TransferPhase.Saving)
        send(job, FileCommand.Saving)
        val state = job.state
        val targets = checkNotNull(job.targets)
        work(job, {
            FileTransferStorage.verify(job.directory, state.entries)
            saving.acquire()
            try { storage.save(state.id, job.directory, state.entries, targets) }
            finally { saving.release() }
        }) { places, error ->
            when (error) {
                null -> complete(job, TransferPhase.Completed, places)
                is IntegrityException -> complete(job, TransferPhase.Failed)
                else -> blocked(job)
            }
        }
    }

    private fun blocked(job: Job) {
        job.targets = null
        phase(job, TransferPhase.DirectoryUnavailable)
        send(job, FileCommand.Blocked)
    }

    private fun disconnect(link: FileLink) {
        if (links[link.peer] !== link) return
        links.remove(link.peer)
        for (job in linkJobs(link).filter { it.state.result == null }) {
            job.outstanding = null
            if (job.phase in reconnectPhases || !job.state.incoming && job.phase == TransferPhase.Saving)
                phase(job, TransferPhase.Reconnecting)
        }
    }

    private fun linkJobs(link: FileLink) = jobs.values.filter { it.state.peer == link.peer && it.state.association == link.association }
    private fun nextOutgoing(state: Journal) = jobs.values.filter {
        !it.state.incoming && it.state.result == null && it.state.peer == state.peer && it.state.association == state.association
    }.minByOrNull { it.state.created }
    private fun find(id: UUID, incoming: Boolean) = jobs[id to incoming]
    private fun activeJob(id: UUID) = (find(id, true) ?: find(id, false))?.takeIf { it.state.result == null }
    private fun link(job: Job) = links[job.state.peer]?.takeIf { it.association == job.state.association }
    private fun send(job: Job, command: FileCommand) { link(job)?.let { send(it, FileFrame(command, job.state.id)) } }

    private fun send(link: FileLink, frame: FileFrame) {
        try { link.write(frame) }
        catch (_: IOException) { link.close() }
    }

    private fun complete(job: Job, result: TransferPhase, places: List<FilePlace>? = null, acknowledge: Boolean = false, notify: Boolean = true) {
        if (job.state.result != null) return
        job.work?.cancel()
        job.outstanding = null
        val state = job.state.copy(result = result, finished = System.currentTimeMillis(), location = places?.firstOrNull()?.label,
            places = places ?: job.state.places, abortAcknowledged = acknowledge)
        try { save(job, state) }
        catch (_: Exception) { if (result == TransferPhase.Completed && job.state.incoming) { blocked(job); return } }
        job.state = state
        if (result == TransferPhase.Completed) measure(job, job.total)
        if (job.work == null) deleteParts(job.directory)
        publishHistory()
        phase(job, result)
        if (notify && job.state.incoming) send(job, resultCommand(result))
        if (!job.state.incoming) {
            if (notify && result == TransferPhase.Canceled && !acknowledge) send(job, FileCommand.Abort)
            nextOutgoing(state)?.takeIf { it.work == null }?.let(::offer)
        }
    }

    private fun <T> work(job: Job, action: () -> T, finished: (T?, Exception?) -> Unit) {
        val work = Work()
        job.work = work
        try {
            workers.execute {
                work.thread = Thread.currentThread()
                var value: T? = null
                var failure: Exception? = null
                try {
                    if (work.canceled) throw InterruptedException()
                    value = action()
                } catch (error: Exception) { failure = error }
                finally { work.thread = null }
                post {
                    job.work = null
                    if (job.state.result == null) finished(value, failure) else deleteParts(job.directory)
                }
            }
        } catch (_: RejectedExecutionException) { job.work = null }
    }

    private fun jobDirectory(state: Journal) = File(directory, "${if (state.incoming) "in" else "out"}-${state.id.toString().replace("-", "")}")

    private fun load() {
        val candidates = directory.listFiles { file -> file.isDirectory && jobName.matches(file.name) } ?: return
        for (path in candidates) {
            try {
                val journal = AtomicFile(File(path, "state.json"))
                val text = try { journal.openRead().bufferedReader().use { it.readText() } }
                catch (_: java.io.FileNotFoundException) { deleteJournal(path, journal); continue }
                val state = Journal.read(JSONObject(text))
                if (!LanWire.isId(state.peer) || !LanWire.isId(state.association) || path != jobDirectory(state)) continue
                if (state.result == null) FileManifest.validate(state.entries)
                val phase = state.result ?: when {
                    state.paused -> TransferPhase.Paused
                    state.incoming && !state.approved -> TransferPhase.AwaitingApproval
                    else -> TransferPhase.Reconnecting
                }
                val job = Job(state, path, phase)
                if (phase == TransferPhase.Completed) job.bytes = job.total
                jobs[state.id to state.incoming] = job
                if (state.result != null) deleteParts(path)
            } catch (_: Exception) { }
        }
    }

    private fun save(job: Job, state: Journal) {
        val file = AtomicFile(File(job.directory, "state.json"))
        val output = file.startWrite()
        try {
            output.write(state.json().toString().toByteArray(Charsets.UTF_8))
            output.fd.sync()
            file.finishWrite(output)
        } catch (error: Exception) { file.failWrite(output); throw error }
    }

    private fun update(job: Job, state: Journal): Boolean = try { save(job, state); job.state = state; true }
    catch (_: Exception) { complete(job, TransferPhase.Failed); false }

    private fun deleteParts(path: File) { path.listFiles { file -> partName.matches(file.name) }?.forEach { it.delete() } }
    private fun deleteJournal(path: File, journal: AtomicFile) { deleteParts(path); journal.delete(); path.delete() }

    private fun measure(job: Job, bytes: Long) {
        val now = SystemClock.elapsedRealtime()
        if (job.sampleTime == 0L || bytes < job.sampleBytes) { job.sampleTime = now; job.sampleBytes = bytes; job.speed = 0.0 }
        else if (now - job.sampleTime >= 250) {
            job.speed = (bytes - job.sampleBytes) * 1000.0 / (now - job.sampleTime)
            job.sampleTime = now
            job.sampleBytes = bytes
        }
        job.bytes = bytes
    }

    private fun phase(job: Job, phase: TransferPhase) {
        val next = if (job.state.result == null && job.state.paused) TransferPhase.Paused else phase
        val immediate = job.phase != next
        job.phase = next
        if (next != TransferPhase.Transferring) { job.sampleTime = 0; job.speed = 0.0 }
        if (immediate || SystemClock.elapsedRealtime() - lastUpdate >= 150) publish()
    }

    private fun publish() {
        lastUpdate = SystemClock.elapsedRealtime()
        val active = jobs.values.filter { it.state.result == null }.sortedByDescending { it.state.created }
        val recent = jobs.values.filter { it.state.result != null && !it.state.historyHidden }
            .sortedByDescending { it.state.finished ?: it.state.created }.take(32)
        snapshot = (active + recent).map { job -> FileTransferView(job.state.id, job.state.peer, job.state.incoming,
            job.state.entries.firstOrNull()?.name.orEmpty(), job.state.entries.size, job.bytes, job.total, job.speed,
            job.phase, job.state.location) }
        listeners.forEach { it() }
    }

    private fun publishHistory() {
        history = jobs.values.mapNotNull { job ->
            val state = job.state
            val result = state.result?.takeUnless { state.historyHidden } ?: return@mapNotNull null
            FileTransferRecord(state.id, state.peer, state.peerName, state.incoming, state.finished ?: state.created,
                result, job.total, state.location, state.entries, state.places)
        }.sortedByDescending { it.time }
    }

    override fun close() {
        commands.shutdownNow()
        workers.shutdownNow()
    }

    companion object {
        private val jobName = Regex("(in|out)-[a-f0-9]{32}")
        private val partName = Regex("[0-9]+\\.part")
        private val senderCommands = setOf(FileCommand.Offer, FileCommand.Data, FileCommand.Abort, FileCommand.SenderPaused, FileCommand.SenderFailed)
        private val terminalCommands = setOf(FileCommand.Done, FileCommand.Rejected, FileCommand.Canceled, FileCommand.Failed)
        private val reconnectPhases = setOf(TransferPhase.Transferring, TransferPhase.WaitingForReceiver,
            TransferPhase.RemotePaused, TransferPhase.RemoteDirectoryUnavailable)

        private fun resultCommand(phase: TransferPhase): FileCommand = when (phase) {
            TransferPhase.Completed -> FileCommand.Done
            TransferPhase.Rejected -> FileCommand.Rejected
            TransferPhase.Canceled -> FileCommand.Canceled
            else -> FileCommand.Failed
        }

        private fun offsetsFor(entries: List<TransferEntry>): LongArray {
            val offsets = LongArray(entries.size + 1)
            for ((index, entry) in entries.withIndex()) offsets[index + 1] = offsets[index] + entry.size.coerceAtLeast(0)
            return offsets
        }
    }
}
