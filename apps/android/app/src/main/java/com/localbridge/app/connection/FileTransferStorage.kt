package com.localbridge.app.connection

import android.Manifest
import android.content.ContentResolver
import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.media.MediaScannerConnection
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.DocumentsContract
import android.provider.DocumentsContract.Document
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.webkit.MimeTypeMap
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.file.FileAlreadyExistsException
import java.nio.file.Files
import java.security.MessageDigest
import java.util.Locale
import java.util.UUID

internal class TransferSource(
    val name: String,
    val open: (() -> InputStream)? = null,
    val children: (() -> List<TransferSource>)? = null,
    val place: FilePlace? = null,
)

internal data class FilePlace(val item: String?, val directory: String?, val label: String?)
internal data class StagedFiles(val entries: List<TransferEntry>, val places: List<FilePlace?>)

internal class AndroidTransferSources(private val resolver: ContentResolver) {
    fun documents(uris: List<Uri>): List<TransferSource> = uris.map { uri ->
        if (uri.scheme != ContentResolver.SCHEME_CONTENT) throw IOException("Selected file unavailable")
        val name = resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) cursor.getString(0) else null
        } ?: throw IOException("Selected file unavailable")
        val extension = if ('.' in name) null else resolver.getType(uri)?.let(MimeTypeMap.getSingleton()::getExtensionFromMimeType)
        retain(uri)
        TransferSource(if (extension == null) name else "$name.$extension", open = { resolver.read(uri) },
            place = FilePlace(uri.toString(), uri.toString(), null))
    }

    fun directory(tree: Uri): List<TransferSource> {
        val root = DocumentTree(resolver, tree)
        val name = root.name() ?: throw IOException("Selected folder unavailable")
        retain(tree)
        return listOf(folder(root, name))
    }

    private fun folder(tree: DocumentTree, name: String): TransferSource = TransferSource(name, children = {
        tree.children().map { child ->
            if (child.mime == Document.MIME_TYPE_DIR) folder(tree.child(child.uri), child.name)
            else TransferSource(child.name, open = { resolver.read(child.uri) },
                place = FilePlace(child.uri.toString(), tree.node.toString(), null))
        }
    }, place = FilePlace(tree.node.toString(), tree.node.toString(), null))

    private fun retain(uri: Uri) {
        try { resolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
        catch (_: SecurityException) { }
    }
}

internal class IntegrityException : IOException("File integrity check failed")

internal object FileTransferStorage {
    fun part(folder: File, index: Int) = File(folder, "$index.part")

    fun stage(folder: File, sources: List<TransferSource>): StagedFiles {
        val manifest = mutableListOf<TransferEntry>()
        val places = mutableListOf<FilePlace?>()

        fun add(source: TransferSource, parent: Int, depth: Int) {
            checkCanceled()
            if (manifest.size >= FileManifest.maxItems || depth >= FileManifest.maxDepth)
                throw IOException("Selected file tree is too large")
            val index = manifest.size
            val name = FileManifest.portableName(source.name)
            places.add(source.place)
            val children = source.children
            if (children != null) {
                manifest.add(TransferEntry(parent, name, -1, null))
                children().forEach { add(it, index, depth + 1) }
            } else {
                val file = part(folder, index)
                val digest = (source.open?.invoke() ?: throw IOException("Selected file unavailable")).use { input ->
                    file.outputStream().use { output -> copyAndHash(input, output).also { output.fd.sync() } }
                }
                manifest.add(TransferEntry(parent, name, file.length(), digest))
            }
        }

        sources.forEach { add(it, -1, 0) }
        return StagedFiles(manifest, places)
    }

    fun verify(folder: File, entries: List<TransferEntry>) {
        for ((index, entry) in entries.withIndex()) {
            checkCanceled()
            if (entry.isDirectory) continue
            val file = part(folder, index)
            if (!file.exists() || file.length() != entry.size || file.inputStream().use(::copyAndHash) != entry.hash) throw IntegrityException()
        }
    }

    fun copyAndHash(input: InputStream, output: OutputStream? = null, limit: Long = Long.MAX_VALUE): String {
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(FileFrame.chunkSize)
        var remaining = limit
        while (true) {
            checkCanceled()
            val count = input.read(buffer)
            if (count < 0) break
            if (count > remaining) throw IntegrityException()
            remaining -= count
            digest.update(buffer, 0, count)
            output?.write(buffer, 0, count)
        }
        return LanWire.hex(digest.digest())
    }

    fun checkCanceled() {
        if (Thread.currentThread().isInterrupted) throw InterruptedException()
    }
}

internal class AndroidReceiveStorage(
    private val context: Context,
    private val localTargets: ((Boolean) -> File)? = null,
    private val sharedFolderName: String = "LocalBridge",
) {
    private val resolver = context.contentResolver
    private val settings = context.getSharedPreferences(if (sharedFolderName == "LocalBridge") "localbridge" else "$sharedFolderName-receive", Context.MODE_PRIVATE)

    fun configured(photos: Boolean): Uri? = settings.getString(key(photos), null)?.let(Uri::parse)

    fun label(photos: Boolean): String = configured(photos)?.let { uri ->
        try { DocumentsContract.getTreeDocumentId(uri).substringAfter(':') }
        catch (_: IllegalArgumentException) { "" }
    } ?: "${if (photos) Environment.DIRECTORY_PICTURES else Environment.DIRECTORY_DOWNLOADS}/$sharedFolderName"

    fun configure(photos: Boolean, uri: Uri?): Boolean {
        if (uri != null && !grant(uri)) return false
        return settings.edit().putString(key(photos), uri?.toString()).commit()
    }

    fun grant(uri: Uri): Boolean = try {
        if (!DocumentsContract.isTreeUri(uri)) false else {
            resolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            true
        }
    } catch (_: SecurityException) { false }
      catch (_: IllegalArgumentException) { false }

    fun prepare(entries: List<TransferEntry>, temporary: String?): Array<Folder?> {
        val roots = arrayOfNulls<Folder>(2)
        for (photos in entries.filter { it.parent < 0 }.map { it.isPhoto }.distinct()) {
            val tree = temporary?.let(Uri::parse) ?: configured(photos)
            roots[if (photos) 1 else 0] = when {
                tree != null -> documentRoot(tree)
                localTargets != null -> localRoot(localTargets.invoke(photos), scan = false)
                Build.VERSION.SDK_INT >= 29 -> mediaRoot(photos)
                else -> legacyRoot(photos)
            }
        }
        return roots
    }

    fun save(id: UUID, staging: File, entries: List<TransferEntry>, roots: Array<Folder?>): List<FilePlace> {
        val folders = mutableMapOf<Int, Folder>()
        val used = mutableSetOf<String>()
        val parents = entries.map { it.parent }.toSet()
        return entries.mapIndexed { index, entry ->
            FileTransferStorage.checkCanceled()
            val folder = checkNotNull(if (entry.parent < 0) roots[if (entry.isPhoto) 1 else 0] else folders[entry.parent])
            if (entry.isDirectory) {
                val child = folder.directory(entry.name, used, index !in parents)
                folders[index] = child
                used.add(child.location)
                child.place(null)
            } else {
                val item = folder.save(entry, FileTransferStorage.part(staging, index), "$id-$index")
                folder.place(item)
            }
        }
    }

    fun restage(staging: File, record: FileTransferRecord): StagedFiles {
        val places = checkNotNull(record.places)
        for ((index, entry) in record.entries.withIndex()) {
            FileTransferStorage.checkCanceled()
            if (entry.isDirectory) continue
            val item = checkNotNull(places[index]?.item)
            val target = FileTransferStorage.part(staging, index)
            val source = if (item.startsWith('/')) File(item).inputStream() else resolver.read(Uri.parse(item))
            val digest = source.use { input -> target.outputStream().use { output ->
                FileTransferStorage.copyAndHash(input, output, entry.size).also { output.fd.sync() }
            } }
            if (target.length() != entry.size || digest != entry.hash) throw IntegrityException()
        }
        return StagedFiles(record.entries, places)
    }

    private fun key(photos: Boolean) = if (photos) "photoFolder" else "fileFolder"

    private fun documentRoot(uri: Uri): Folder {
        val tree = DocumentTree(resolver, uri)
        if (!tree.canCreate()) throw IOException("Receive directory unavailable")
        return DocumentFolder(tree, DocumentsContract.getTreeDocumentId(uri).substringAfter(':'))
    }

    @Suppress("DEPRECATION")
    private fun legacyRoot(photos: Boolean): Folder {
        if (context.checkSelfPermission(Manifest.permission.WRITE_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED)
            throw IOException("Receive directory unavailable")
        val root = Environment.getExternalStoragePublicDirectory(if (photos) Environment.DIRECTORY_PICTURES else Environment.DIRECTORY_DOWNLOADS)
        return localRoot(File(root, sharedFolderName), scan = true)
    }

    private fun localRoot(file: File, scan: Boolean): Folder {
        if (!file.isDirectory && !file.mkdirs() || !file.canWrite()) throw IOException("Receive directory unavailable")
        return LocalFolder(file, scan)
    }

    @android.annotation.TargetApi(29)
    private fun mediaRoot(photos: Boolean): Folder {
        if (Environment.getExternalStorageState() != Environment.MEDIA_MOUNTED) throw IOException("Receive directory unavailable")
        val directory = if (photos) Environment.DIRECTORY_PICTURES else Environment.DIRECTORY_DOWNLOADS
        val collection = if (photos) MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
            else MediaStore.Downloads.EXTERNAL_CONTENT_URI
        return MediaFolder(collection, "$directory/$sharedFolderName/")
    }

    internal abstract class Folder(val location: String, private val directory: String?) {
        abstract fun directory(name: String, used: Set<String>, empty: Boolean): Folder
        abstract fun save(entry: TransferEntry, source: File, token: String): String
        fun place(item: String?) = FilePlace(item, directory, location)
    }

    private inner class LocalFolder(private val file: File, private val scan: Boolean) : Folder(file.absolutePath, file.absolutePath) {
        override fun directory(name: String, used: Set<String>, empty: Boolean): Folder {
            for (suffix in 0..9999) {
                val child = File(file, candidate(name, suffix, true))
                if (child.absolutePath !in used && !Files.isSymbolicLink(child.toPath()) && (child.isDirectory || child.mkdir()))
                    return LocalFolder(child, scan)
            }
            throw IOException("No available folder name")
        }

        override fun save(entry: TransferEntry, source: File, token: String): String {
            for (suffix in 0..9999) {
                FileTransferStorage.checkCanceled()
                val child = File(file, candidate(entry.name, suffix, false))
                if (Files.isSymbolicLink(child.toPath())) continue
                if (child.exists()) {
                    if (child.isFile && child.length() == entry.size && child.inputStream().use(::hash) == entry.hash) return child.absolutePath
                    continue
                }
                val temp = File.createTempFile(".localbridge-", ".tmp", file)
                try {
                    temp.outputStream().use { writeVerified(entry, source, it) }
                    FileTransferStorage.checkCanceled()
                    try { Files.move(temp.toPath(), child.toPath()) }
                    catch (_: FileAlreadyExistsException) {
                        if (child.isFile && !Files.isSymbolicLink(child.toPath()) && child.length() == entry.size &&
                            child.inputStream().use(::hash) == entry.hash) return child.absolutePath
                        continue
                    }
                    if (scan) MediaScannerConnection.scanFile(context, arrayOf(child.absolutePath), null, null)
                    return child.absolutePath
                } finally { temp.delete() }
            }
            throw IOException("No available file name")
        }
    }

    private inner class DocumentFolder(private val tree: DocumentTree, location: String) : Folder(location, tree.node.toString()) {
        override fun directory(name: String, used: Set<String>, empty: Boolean): Folder {
            val children = tree.children().associateBy { it.name.lowercase(Locale.ROOT) }
            for (suffix in 0..9999) {
                val label = candidate(name, suffix, true)
                if ("$location/$label" in used) continue
                val child = children[label.lowercase(Locale.ROOT)]
                if (child != null && child.mime != Document.MIME_TYPE_DIR) continue
                val uri = child?.uri ?: tree.create(Document.MIME_TYPE_DIR, label)
                return DocumentFolder(tree.child(uri), "$location/${child?.name ?: tree.child(uri).name() ?: label}")
            }
            throw IOException("No available folder name")
        }

        override fun save(entry: TransferEntry, source: File, token: String): String {
            val children = tree.children().associateBy { it.name.lowercase(Locale.ROOT) }
            for (suffix in 0..9999) {
                FileTransferStorage.checkCanceled()
                val label = candidate(entry.name, suffix, false)
                val child = children[label.lowercase(Locale.ROOT)]
                if (child != null) {
                    if (child.mime != Document.MIME_TYPE_DIR && (child.size == null || child.size == entry.size) &&
                        resolver.read(child.uri).use(::hash) == entry.hash) return child.uri.toString()
                    continue
                }
                val type = mime(entry.name)
                val temp = tree.create(type, "LocalBridge-$token.tmp")
                var saved = false
                try {
                    resolver.write(temp).use { writeVerified(entry, source, it) }
                    FileTransferStorage.checkCanceled()
                    val uri = DocumentsContract.renameDocument(resolver, temp, label) ?: throw IOException("Unable to finalize received file")
                    saved = true
                    return uri.toString()
                } finally {
                    if (!saved) runCatching { DocumentsContract.deleteDocument(resolver, temp) }
                }
            }
            throw IOException("No available file name")
        }
    }

    @android.annotation.TargetApi(29)
    private inner class MediaFolder(private val collection: Uri, private val path: String) : Folder(path.trimEnd('/'),
        DocumentsContract.buildDocumentUri("com.android.externalstorage.documents", "primary:${path.trimEnd('/')}").toString()) {
        override fun directory(name: String, used: Set<String>, empty: Boolean): Folder {
            for (suffix in 0..9999) {
                val label = candidate(name, suffix, true)
                val child = "$path$label/"
                if (child.trimEnd('/') in used || find(label).isNotEmpty()) continue
                val result = MediaFolder(collection, child)
                if (empty) result.materialize()
                return result
            }
            throw IOException("No available folder name")
        }

        override fun save(entry: TransferEntry, source: File, token: String): String {
            for (suffix in 0..9999) {
                FileTransferStorage.checkCanceled()
                val name = candidate(entry.name, suffix, false)
                val children = find(name)
                if (children.isNotEmpty()) {
                    val existing = children.firstOrNull { (uri, size) -> size == entry.size && resolver.read(uri).use(::hash) == entry.hash }
                    if (existing != null) return existing.first.toString()
                    continue
                }
                val uri = insert(name, mime(entry.name))
                var saved = false
                try {
                    resolver.write(uri).use { writeVerified(entry, source, it) }
                    FileTransferStorage.checkCanceled()
                    val finalized = ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }
                    if (resolver.update(uri, finalized, null, null) != 1) throw IOException("Unable to finalize received file")
                    saved = true
                    return uri.toString()
                } finally { if (!saved) runCatching { resolver.delete(uri, null, null) } }
            }
            throw IOException("No available file name")
        }

        private fun find(name: String): List<Pair<Uri, Long>> {
            val columns = arrayOf(MediaStore.MediaColumns._ID, MediaStore.MediaColumns.SIZE)
            return resolver.query(collection, columns, "relative_path = ? AND _display_name = ? AND is_pending = 0", arrayOf(path, name), null)
                ?.use { cursor -> buildList { while (cursor.moveToNext()) add(ContentUris.withAppendedId(collection, cursor.getLong(0)) to cursor.getLong(1)) } }
                ?: throw IOException("Receive directory unavailable")
        }

        private fun insert(name: String, type: String): Uri {
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.RELATIVE_PATH, path)
                put(MediaStore.MediaColumns.DISPLAY_NAME, name)
                put(MediaStore.MediaColumns.MIME_TYPE, type)
                put(MediaStore.MediaColumns.IS_PENDING, 1)
            }
            return resolver.insert(collection, values) ?: throw IOException("Receive directory unavailable")
        }

        private fun materialize() {
            val uri = insert("LocalBridge-${UUID.randomUUID()}.tmp", "application/octet-stream")
            try { resolver.write(uri).close() }
            finally { resolver.delete(uri, null, null) }
        }
    }
}

private data class DocumentChild(val uri: Uri, val name: String, val mime: String, val size: Long?)

private class DocumentTree(private val resolver: ContentResolver, private val tree: Uri,
    val node: Uri = DocumentsContract.buildDocumentUriUsingTree(tree, DocumentsContract.getTreeDocumentId(tree))) {
    fun child(uri: Uri): DocumentTree = DocumentTree(resolver, tree, uri)

    fun name(): String? = resolver.query(node, arrayOf(Document.COLUMN_DISPLAY_NAME), null, null, null)?.use {
        if (it.moveToFirst()) it.getString(0) else null
    }

    fun canCreate(): Boolean = resolver.query(node, arrayOf(Document.COLUMN_MIME_TYPE, Document.COLUMN_FLAGS), null, null, null)?.use {
        it.moveToFirst() && it.getString(0) == Document.MIME_TYPE_DIR && it.getInt(1) and Document.FLAG_DIR_SUPPORTS_CREATE != 0
    } == true

    fun children(): List<DocumentChild> {
        val uri = DocumentsContract.buildChildDocumentsUriUsingTree(tree, DocumentsContract.getDocumentId(node))
        val columns = arrayOf(Document.COLUMN_DOCUMENT_ID, Document.COLUMN_DISPLAY_NAME, Document.COLUMN_MIME_TYPE, Document.COLUMN_SIZE)
        return resolver.query(uri, columns, null, null, null)?.use { cursor -> buildList {
            while (cursor.moveToNext()) {
                val child = DocumentsContract.buildDocumentUriUsingTree(tree, cursor.getString(0))
                add(DocumentChild(child, cursor.getString(1), cursor.getString(2), if (cursor.isNull(3)) null else cursor.getLong(3)))
            }
        } } ?: throw IOException("Folder unavailable")
    }

    fun create(mime: String, name: String): Uri = DocumentsContract.createDocument(resolver, node, mime, name)
        ?: throw IOException("Receive directory unavailable")
}

private fun ContentResolver.read(uri: Uri): InputStream = openInputStream(uri) ?: throw IOException("File unavailable")
private fun ContentResolver.write(uri: Uri): OutputStream = openOutputStream(uri, "w") ?: throw IOException("Receive file unavailable")
private fun hash(input: InputStream): String = FileTransferStorage.copyAndHash(input)
private fun candidate(name: String, suffix: Int, directory: Boolean): String =
    if (suffix == 0) name else FileManifest.numberedName(name, suffix, directory)
private fun mime(name: String): String = MimeTypeMap.getSingleton().getMimeTypeFromExtension(name.substringAfterLast('.', "").lowercase(Locale.ROOT))
    ?: "application/octet-stream"
private fun writeVerified(entry: TransferEntry, source: File, output: OutputStream) {
    val digest = source.inputStream().use { FileTransferStorage.copyAndHash(it, output) }
    if (digest != entry.hash || source.length() != entry.size) throw IntegrityException()
}
