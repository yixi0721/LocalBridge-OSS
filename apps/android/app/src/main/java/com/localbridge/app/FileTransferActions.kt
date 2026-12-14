package com.localbridge.app

import android.Manifest
import android.content.ClipboardManager
import android.content.ContentResolver
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.DocumentsContract
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import com.localbridge.app.connection.LanBridge
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.UUID

internal class FileTransferActions(
    val pickerOpen: Boolean,
    val fileCount: Int,
    val folderCount: Int,
    val photoDirectory: String,
    val fileDirectory: String,
    val pickPhotos: (String) -> Unit,
    val pickDocuments: () -> Unit,
    val pickFolder: () -> Unit,
    val paste: () -> Unit,
    val send: (String) -> Unit,
    val clear: () -> Unit,
    val changeDirectory: (Boolean) -> Unit,
    val retry: (UUID) -> Unit,
    val temporaryDirectory: (UUID) -> Unit,
)

@Composable
internal fun fileTransferActions(bridge: LanBridge?, onQueued: () -> Unit): FileTransferActions {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val transfers = bridge?.files
    val storage = transfers?.storage
    var photosTarget by rememberSaveable { mutableStateOf<String?>(null) }
    var receiveChoice by rememberSaveable { mutableStateOf<String?>(null) }
    var legacyTransfer by rememberSaveable { mutableStateOf<String?>(null) }
    var pickerOpen by rememberSaveable { mutableStateOf(false) }
    var documents by rememberSaveable { mutableStateOf(arrayListOf<String>()) }
    var folders by rememberSaveable { mutableStateOf(arrayListOf<String>()) }
    var directories by remember(storage) {
        mutableStateOf((storage?.label(true) ?: "Pictures/LocalBridge") to (storage?.label(false) ?: "Download/LocalBridge"))
    }

    fun show(message: String) { Toast.makeText(context, message, Toast.LENGTH_SHORT).show() }
    fun queued(id: UUID?) {
        if (id == null) show("无法发送，请检查设备连接") else onQueued()
    }
    fun addSelection(uris: List<Uri>) {
        val supported = uris.filter { it.scheme == ContentResolver.SCHEME_CONTENT }
        val (trees, files) = supported.partition(DocumentsContract::isTreeUri)
        folders = ArrayList((folders + trees.map(Uri::toString)).distinct())
        documents = ArrayList((documents + files.map(Uri::toString)).distinct())
    }

    val photoPicker = rememberLauncherForActivityResult(ActivityResultContracts.PickMultipleVisualMedia()) { uris ->
        pickerOpen = false
        val target = photosTarget
        photosTarget = null
        if (target != null && uris.isNotEmpty()) queued(bridge?.sendDocuments(target, uris))
    }
    val filePicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
        pickerOpen = false
        addSelection(uris)
    }
    val folderPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        pickerOpen = false
        if (uri != null) addSelection(listOf(uri))
    }
    val receiverPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        pickerOpen = false
        val choice = receiveChoice
        receiveChoice = null
        if (uri != null && choice != null && storage != null) {
            scope.launch {
                when (choice) {
                    "photos", "files" -> {
                        val saved = withContext(Dispatchers.IO) { storage.configure(choice == "photos", uri) }
                        if (saved) directories = storage.label(true) to storage.label(false)
                        else show("无法保存该接收目录")
                    }
                    else -> {
                        val granted = withContext(Dispatchers.IO) { storage.grant(uri) }
                        if (granted) transfers.resume(UUID.fromString(choice), uri)
                        else show("无法访问该临时目录")
                    }
                }
            }
        }
    }
    val legacyPicker = rememberLauncherForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { result ->
        pickerOpen = false
        val transfer = legacyTransfer
        legacyTransfer = null
        if (transfer != null && result[Manifest.permission.WRITE_EXTERNAL_STORAGE] == true) transfers?.resume(UUID.fromString(transfer))
        else if (transfer != null) show("可选择临时目录继续接收")
    }

    fun chooseReceive(choice: String) {
        receiveChoice = choice
        pickerOpen = true
        receiverPicker.launch(null)
    }

    return FileTransferActions(
        pickerOpen, documents.size, folders.size, directories.first, directories.second,
        pickPhotos = { id ->
            photosTarget = id
            pickerOpen = true
            photoPicker.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly))
        },
        pickDocuments = { pickerOpen = true; filePicker.launch(arrayOf("*/*")) },
        pickFolder = { pickerOpen = true; folderPicker.launch(null) },
        paste = {
            val clip = context.getSystemService(ClipboardManager::class.java)?.primaryClip
            val uris = if (clip == null) emptyList() else (0 until clip.itemCount).mapNotNull { i ->
                val item = clip.getItemAt(i)
                (item.uri ?: item.intent?.data)?.takeIf { it.scheme == ContentResolver.SCHEME_CONTENT }
            }
            if (uris.isNotEmpty()) addSelection(uris) else show("剪贴板没有文件")
        },
        send = { id ->
            val batch = bridge?.sendSelection(id, documents.map(Uri::parse), folders.map(Uri::parse))
            if (batch != null) { documents = arrayListOf(); folders = arrayListOf() }
            queued(batch)
        },
        clear = { documents = arrayListOf(); folders = arrayListOf() },
        changeDirectory = { photos -> chooseReceive(if (photos) "photos" else "files") },
        retry = { id ->
            if (Build.VERSION.SDK_INT <= 28 && context.checkSelfPermission(Manifest.permission.WRITE_EXTERNAL_STORAGE) != PackageManager.PERMISSION_GRANTED) {
                legacyTransfer = id.toString()
                pickerOpen = true
                legacyPicker.launch(arrayOf(Manifest.permission.READ_EXTERNAL_STORAGE, Manifest.permission.WRITE_EXTERNAL_STORAGE))
            } else transfers?.resume(id)
        },
        temporaryDirectory = { id -> chooseReceive(id.toString()) },
    )
}
