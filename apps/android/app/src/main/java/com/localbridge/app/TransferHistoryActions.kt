package com.localbridge.app

import android.content.ClipData
import android.content.ClipboardManager
import android.content.ContentResolver
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Environment
import android.provider.DocumentsContract
import android.webkit.MimeTypeMap
import android.widget.Toast
import androidx.core.content.FileProvider
import com.localbridge.app.connection.FilePlace
import java.io.File
import java.io.InputStream
import java.util.Locale

class ReceivedFileProvider : FileProvider()

internal fun historyNotice(context: Context, message: String) = Toast.makeText(context, message, Toast.LENGTH_SHORT).show()

internal fun copyTransferText(context: Context, text: String) {
    runCatching { checkNotNull(context.getSystemService(ClipboardManager::class.java)).setPrimaryClip(ClipData.newPlainText("LocalBridge", text)) }
        .onSuccess { historyNotice(context, "已复制") }
        .onFailure { historyNotice(context, "无法复制") }
}

internal fun openTransferLink(context: Context, link: Uri) {
    runCatching { context.startActivity(Intent(Intent.ACTION_VIEW, link).addCategory(Intent.CATEGORY_BROWSABLE)) }
        .onFailure { historyNotice(context, "无法打开链接") }
}

internal fun openTransferFile(context: Context, item: String, name: String) {
    runCatching {
        val uri = if (item.startsWith('/')) {
            val file = File(item)
            check(file.isFile)
            FileProvider.getUriForFile(context, "${context.packageName}.received-files", file)
        } else {
            Uri.parse(item).also { check(it.scheme == ContentResolver.SCHEME_CONTENT) }
        }
        val type = context.contentResolver.getType(uri)
            ?: MimeTypeMap.getSingleton().getMimeTypeFromExtension(name.substringAfterLast('.', "").lowercase(Locale.ROOT))
            ?: "application/octet-stream"
        context.startActivity(Intent(Intent.ACTION_VIEW).setDataAndType(uri, type).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION))
    }.onFailure { historyNotice(context, "无法打开原文件") }
}

internal fun openTransferDirectory(context: Context, target: Uri) {
    runCatching {
        context.startActivity(Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*")
            .putExtra(DocumentsContract.EXTRA_INITIAL_URI, target))
    }.onFailure { historyNotice(context, "无法打开原目录") }
}

@Suppress("DEPRECATION")
internal fun transferDirectory(place: FilePlace?, legacy: String?): Uri? {
    val location = place?.directory ?: legacy ?: return null
    if (location.startsWith("content://")) return Uri.parse(location)
    val primary = Environment.getExternalStorageDirectory().absolutePath.trimEnd('/') + "/"
    val relative = when {
        location.startsWith(primary) -> location.removePrefix(primary)
        location.startsWith("Pictures/") || location.startsWith("Download/") -> location
        else -> return null
    }
    return DocumentsContract.buildDocumentUri("com.android.externalstorage.documents", "primary:$relative")
}

internal fun loadTransferThumbnail(context: Context, item: String): Bitmap? = runCatching {
    fun open(): InputStream? = if (item.startsWith('/')) File(item).inputStream()
        else context.contentResolver.openInputStream(Uri.parse(item))
    val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
    open()?.use { BitmapFactory.decodeStream(it, null, bounds) }
    val longest = maxOf(bounds.outHeight, bounds.outWidth)
    if (longest <= 0) return null
    var sample = 1
    while (longest / sample > 176) sample *= 2
    val options = BitmapFactory.Options().apply { inSampleSize = sample }
    open()?.use { BitmapFactory.decodeStream(it, null, options) }
}.getOrNull()
