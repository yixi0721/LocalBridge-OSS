package com.localbridge.app

import android.os.Handler
import android.os.Looper
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.localbridge.app.connection.FileTransferRecord
import com.localbridge.app.connection.FileTransferView
import com.localbridge.app.connection.LanBridge
import com.localbridge.app.connection.TextTransferRecord
import com.localbridge.app.connection.TextTransfers
import com.localbridge.app.connection.TransferPhase
import com.localbridge.app.connection.TransferText
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.time.Instant
import java.time.ZoneId
import java.time.format.DateTimeFormatter

internal sealed interface HistoryEntry {
    val key: String
    val incoming: Boolean
    val time: Long

    data class Files(val record: FileTransferRecord) : HistoryEntry {
        override val key get() = "file-history-${record.id}-${record.incoming}"
        override val incoming get() = record.incoming
        override val time get() = record.time
    }

    data class Message(val record: TextTransferRecord) : HistoryEntry {
        override val key get() = "text-history-${record.id}-${record.incoming}"
        override val incoming get() = record.incoming
        override val time get() = record.time
    }
}

internal enum class HistoryFilter(val label: String) {
    All("全部"), Sent("发送"), Received("接收"), Active("传输中");

    fun accepts(incoming: Boolean) = when (this) {
        Sent -> !incoming
        Received -> incoming
        else -> true
    }
}

@Composable
internal fun textTransferSnapshot(texts: TextTransfers?): List<TextTransferRecord> {
    val main = remember { Handler(Looper.getMainLooper()) }
    var snapshot by remember(texts) { mutableStateOf(texts?.snapshot.orEmpty()) }
    DisposableEffect(texts) {
        var attached = true
        val listener: () -> Unit = { main.post { if (attached) snapshot = texts?.snapshot.orEmpty() } }
        texts?.addListener(listener)
        snapshot = texts?.snapshot.orEmpty()
        onDispose { attached = false; texts?.removeListener(listener) }
    }
    return snapshot
}

@Composable
internal fun TransferHistoryPage(files: List<FileTransferView>, pending: List<HistoryEntry.Message>, history: List<HistoryEntry>,
    devices: List<BridgeDevice>, bridge: LanBridge?, actions: FileTransferActions, filter: HistoryFilter,
    selectFilter: (HistoryFilter) -> Unit, view: (HistoryEntry) -> Unit) {
    val activeFiles = files.filter { filter.accepts(it.incoming) }
    val activeText = pending.filter { filter.accepts(it.incoming) }
    val records = remember(history, filter) {
        if (filter == HistoryFilter.Active) emptyList() else history.filter { filter.accepts(it.incoming) }
    }
    LazyColumn(Modifier.fillMaxSize().testTag("transfer-history"), contentPadding = PaddingValues(22.dp, 8.dp, 22.dp, 96.dp),
        verticalArrangement = Arrangement.spacedBy(8.dp)) {
        item("filters") { HistoryFilters(filter, selectFilter) }
        if (activeFiles.isEmpty() && activeText.isEmpty() && records.isEmpty()) item("empty") {
            EmptyCard(Glyph.Transfer, if (filter == HistoryFilter.Active) "暂无进行中的传输" else "暂无传输记录")
        }
        items(activeFiles, key = { "active-file-${it.id}-${it.incoming}" }) {
            FileTransferRow(it, peerName(devices, it.peer), bridge?.files, actions)
        }
        items(activeText, key = { it.key }) { HistoryCard(it, devices, view) }
        items(records, key = { it.key }) { HistoryCard(it, devices, view) }
    }
}

@Composable
internal fun RecentTransferRows(files: List<FileTransferView>, pending: List<HistoryEntry.Message>, history: List<HistoryEntry>,
    devices: List<BridgeDevice>, bridge: LanBridge?, actions: FileTransferActions, view: (HistoryEntry) -> Unit) {
    if (files.isEmpty() && pending.isEmpty() && history.isEmpty()) return
    val activeFiles = files.take(3)
    val rest = (pending.asSequence() + history.asSequence()).take(3 - activeFiles.size)
    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Section(if (files.isEmpty() && pending.isEmpty()) "最近传输" else "传输")
        activeFiles.forEach { item -> key(item.id, item.incoming) {
            FileTransferRow(item, peerName(devices, item.peer), bridge?.files, actions)
        } }
        rest.forEach { entry -> key(entry.key) { HistoryCard(entry, devices, view) } }
    }
}

@Composable
private fun HistoryFilters(selected: HistoryFilter, select: (HistoryFilter) -> Unit) {
    val colors = LocalBridgeColors.current
    val shape = RoundedCornerShape(15.dp)
    Row(Modifier.fillMaxWidth().selectableGroup().background(colors.control, shape).padding(4.dp),
        horizontalArrangement = Arrangement.spacedBy(3.dp)) {
        for (filter in HistoryFilter.entries) {
            val checked = filter == selected
            Text(filter.label, Modifier.weight(1f).testTag("history-filter-${filter.name}").clip(shape)
                .background(if (checked) colors.surface else Color.Transparent)
                .selectable(checked, role = Role.Tab) { select(filter) }.padding(vertical = 14.dp),
                color = if (checked) colors.accentInk else colors.muted, textAlign = TextAlign.Center,
                style = MaterialTheme.typography.labelLarge, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
    }
}

@Composable
private fun HistoryCard(entry: HistoryEntry, devices: List<BridgeDevice>, view: (HistoryEntry) -> Unit) {
    val colors = LocalBridgeColors.current
    val caption = when (entry) {
        is HistoryEntry.Files -> direction(entry.incoming, peerName(devices, entry.record.peer, entry.record.peerName))
        is HistoryEntry.Message -> direction(entry.incoming, peerName(devices, entry.record.peer, entry.record.peerName))
    }
    val status = when (entry) {
        is HistoryEntry.Files -> phaseLabel(entry.record.phase, 0.0).takeUnless { entry.record.phase == TransferPhase.Completed }
        is HistoryEntry.Message -> if (entry.record.active) "等待确认" else phaseLabel(entry.record.phase, 0.0)
            .takeUnless { entry.record.phase == TransferPhase.Completed }
    }
    Card(Modifier.testTag(entry.key)) {
        Row(Modifier.fillMaxWidth().clickable(onClickLabel = "查看", role = Role.Button) { view(entry) }.padding(12.dp),
            verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(9.dp)) {
            when (entry) {
                is HistoryEntry.Files -> HistoryThumbnail(entry.record)
                is HistoryEntry.Message -> IconTile(Glyph.Text)
            }
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                val title = when (entry) {
                    is HistoryEntry.Files -> fileRecordTitle(entry.record)
                    is HistoryEntry.Message -> entry.record.text.lineSequence().map(String::trim).firstOrNull(String::isNotEmpty)?.take(160).orEmpty()
                }
                Text(title, color = colors.ink, style = MaterialTheme.typography.labelLarge, maxLines = 1, overflow = TextOverflow.Ellipsis)
                Row(horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(caption, Modifier.weight(1f, fill = false), color = colors.muted,
                        style = MaterialTheme.typography.labelMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    if (entry is HistoryEntry.Files && entry.record.entries.isNotEmpty())
                        Text("· ${byteLabel(entry.record.size.toDouble())}", color = colors.muted,
                            style = MaterialTheme.typography.labelMedium, maxLines = 1)
                }
                val time = remember(entry.time) { historyClock.format(Instant.ofEpochMilli(entry.time).atZone(ZoneId.systemDefault())) }
                Text(listOfNotNull(time, status).joinToString("  ·  "), color = colors.muted, style = MaterialTheme.typography.labelMedium)
            }
            LineIcon(Glyph.Arrow, colors.muted, Modifier.size(16.dp))
        }
    }
}

private val historyClock = DateTimeFormatter.ofPattern("MM-dd HH:mm")
private fun peerName(devices: List<BridgeDevice>, peer: String, saved: String? = null) =
    devices.firstOrNull { it.id == peer }?.name ?: saved ?: "已配对设备"
private fun direction(incoming: Boolean, peer: String) = if (incoming) "来自 $peer" else "发送到 $peer"

private fun fileRecordTitle(record: FileTransferRecord): String {
    val top = record.entries.filter { it.parent < 0 }
    val name = top.firstOrNull()?.name ?: "文件"
    return if (top.size > 1) "$name 等 ${top.size} 项" else name
}

@Composable
private fun HistoryThumbnail(record: FileTransferRecord) {
    val context = LocalContext.current
    val photo = record.entries.indexOfFirst { it.isPhoto }
    val source = record.places?.getOrNull(photo)?.item
    val image by produceState<ImageBitmap?>(null, source) {
        value = source?.let { item -> withContext(Dispatchers.IO) { loadTransferThumbnail(context, item)?.asImageBitmap() } }
    }
    if (image != null) Image(checkNotNull(image), null, Modifier.size(40.dp).clip(RoundedCornerShape(12.dp)), contentScale = ContentScale.Crop)
    else IconTile(if (photo >= 0) Glyph.Photo else if (record.entries.firstOrNull()?.isDirectory == true) Glyph.Folder else Glyph.File)
}

@Composable
internal fun TextTransferComposer(device: String, send: (String) -> Boolean, dismiss: () -> Unit) {
    val focus = remember { FocusRequester() }
    var text by rememberSaveable(device) { mutableStateOf("") }
    var sendError by rememberSaveable { mutableStateOf(false) }
    val tooLong = text.length > TransferText.maxBytes || text.toByteArray(Charsets.UTF_8).size > TransferText.maxBytes
    BridgeSheet("发送文本", Glyph.Text, dismiss, subtitle = "发送到 $device", initialFocus = focus,
        footer = {
            SheetAction("发送", Glyph.Send, Modifier.fillMaxWidth().testTag("text-compose-send"),
                enabled = TransferText.isValid(text)) { if (send(text)) dismiss() else sendError = true }
        },
    ) {
        val compact = compactSheet()
        OutlinedTextField(text, { text = it; sendError = false },
            Modifier.fillMaxWidth().focusRequester(focus).testTag("text-compose-input"),
            shape = RoundedCornerShape(18.dp), colors = sheetFieldColors(),
            placeholder = { Text("文本或链接") }, minLines = if (compact) 2 else 3,
            maxLines = if (compact) 2 else 6, isError = tooLong || sendError,
            supportingText = when {
                tooLong -> { { Text("文本超过 32 KB") } }
                sendError -> { { Text("无法发送，请检查设备连接") } }
                else -> null
            })
    }
}

@Composable
internal fun ClearTransferHistory(bridge: LanBridge, dismiss: () -> Unit) {
    val colors = LocalBridgeColors.current
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var saving by remember { mutableStateOf(false) }
    AlertDialog(onDismissRequest = { if (!saving) dismiss() }, shape = RoundedCornerShape(24.dp), containerColor = colors.rail,
        title = { Text("清空传输记录？") },
        confirmButton = { FileTextButton("清空", {
            saving = true
            scope.launch {
                val result = withContext(Dispatchers.IO) { bridge.clearHistory().get() }
                saving = false
                if (result) dismiss() else historyNotice(context, "无法清空记录")
            }
        }, Modifier.testTag("history-clear-confirm"), enabled = !saving) },
        dismissButton = { FileTextButton("取消", dismiss, enabled = !saving, primary = false) })
}

@Composable
internal fun TransferRecordDialog(entry: HistoryEntry, bridge: LanBridge?, textReady: Boolean, resent: () -> Unit, dismiss: () -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var deleting by remember(entry.key) { mutableStateOf(false) }
    val message = (entry as? HistoryEntry.Message)?.record
    val file = (entry as? HistoryEntry.Files)?.record
    val active = message?.active == true
    val link = message?.let { TransferText.webLink(it.text) }
    val canResend = !entry.incoming && bridge != null && !active &&
        (file?.canResend == true || message != null && textReady)
    val peerId = file?.peer ?: message?.peer
    val peer = bridge?.snapshot?.devices?.firstOrNull { it.id == peerId }?.name
        ?: file?.peerName ?: message?.peerName ?: "已配对设备"
    val subtitle = listOfNotNull(direction(entry.incoming, peer),
        file?.takeIf { it.entries.isNotEmpty() }?.let { byteLabel(it.size.toDouble()) }).joinToString("  ·  ")
    val glyph = when {
        link != null -> Glyph.Link
        message != null -> Glyph.Text
        file?.entries?.firstOrNull()?.isDirectory == true -> Glyph.Folder
        file?.entries?.firstOrNull()?.isPhoto == true -> Glyph.Photo
        else -> Glyph.File
    }

    fun deleteRecord() {
        deleting = true
        scope.launch {
            val saved = withContext(Dispatchers.IO) {
                if (file != null) bridge?.files?.deleteRecord(file.id, file.incoming)?.get()
                else message?.let { bridge?.texts?.deleteRecord(it)?.get() }
            }
            deleting = false
            if (saved == true) dismiss() else historyNotice(context, "无法删除记录")
        }
    }

    val title = when {
        link != null -> "链接"
        file == null -> "文本"
        file.entries.count { it.parent < 0 } > 1 || file.places?.firstOrNull()?.label != null ||
            file.location != null -> fileRecordTitle(file)
        glyph == Glyph.Folder -> "文件夹"
        glyph == Glyph.Photo -> "照片"
        else -> "文件"
    }
    BridgeSheet(title, glyph, dismiss, subtitle = subtitle, dismissEnabled = !deleting) {
        if (message != null) MessageRecordDetails(message, link)
        else if (file != null) FileRecordDetails(file)

        if (!active) {
            val delete: @Composable (Modifier) -> Unit = { modifier ->
                SheetAction("删除记录", Glyph.Delete, modifier.testTag("history-delete"),
                    SheetActionStyle.Destructive, enabled = !deleting, onClick = ::deleteRecord)
            }
            if (canResend) {
                SheetActionPair(delete) { modifier ->
                    SheetAction("重新发送", Glyph.Send, modifier.testTag("history-resend"),
                        SheetActionStyle.Plain, enabled = !deleting) {
                        val queued = if (file != null) bridge?.resendFiles(file) else message?.let { bridge?.sendText(it.peer, it.text) }
                        if (queued != null) resent() else historyNotice(context, "无法重新发送，请检查设备连接")
                    }
                }
            } else delete(Modifier.fillMaxWidth())
        }
    }
}

@Composable
private fun MessageRecordDetails(record: TextTransferRecord, link: android.net.Uri?) {
    val context = LocalContext.current
    Card {
        SelectionContainer {
            Text(record.text, Modifier.fillMaxWidth().heightIn(max = if (compactSheet()) 190.dp else 260.dp)
                .verticalScroll(rememberScrollState())
                .padding(16.dp).testTag("history-message"), style = MaterialTheme.typography.bodyLarge)
        }
    }
    val copy: @Composable (Modifier) -> Unit = { modifier ->
        SheetAction("复制", Glyph.Copy, modifier.testTag("history-copy")) { copyTransferText(context, record.text) }
    }
    if (link != null) {
        SheetActionPair(copy) { modifier ->
            SheetAction("打开链接", Glyph.Open, modifier.testTag("history-open-link"), SheetActionStyle.Secondary) {
                openTransferLink(context, link)
            }
        }
    } else copy(Modifier.fillMaxWidth())
}

@Composable
private fun FileRecordDetails(record: FileTransferRecord) {
    val colors = LocalBridgeColors.current
    val context = LocalContext.current
    val top = remember(record) { record.entries.indices.filter { record.entries[it].parent < 0 } }
    LazyColumn(Modifier.fillMaxWidth().heightIn(max = 340.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
        items(top, key = { it }) { index ->
            val entry = record.entries[index]
            val place = record.places?.getOrNull(index)
            val legacy = record.location.takeIf { index == 0 }
            val label = place?.label ?: legacy
            val directory = transferDirectory(place, legacy)
            val item = place?.item?.takeUnless { entry.isDirectory }
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                // A full location often ends in the file name. Keep one readable copy below the compact title.
                Column(Modifier.fillMaxWidth().heightIn(max = if (compactSheet()) 124.dp else 190.dp)
                    .verticalScroll(rememberScrollState())) {
                    if (label?.endsWith(entry.name) != true) {
                        Text(entry.name, style = MaterialTheme.typography.bodyMedium, color = colors.ink)
                    }
                    if (label != null) Text(label, style = MaterialTheme.typography.bodyMedium, color = colors.muted)
                }
                val openFile: @Composable (Modifier) -> Unit = { modifier ->
                    if (item != null) SheetAction("打开文件", Glyph.Open, modifier.testTag("history-open-file-$index")) {
                        openTransferFile(context, item, entry.name)
                    }
                }
                val openDirectory: @Composable (Modifier) -> Unit = { modifier ->
                    if (directory != null) SheetAction(if (entry.isDirectory) "打开文件夹" else "打开所在目录",
                        Glyph.Folder, modifier.testTag("history-open-directory-$index"),
                        if (item == null) SheetActionStyle.Primary else SheetActionStyle.Secondary) {
                        openTransferDirectory(context, directory)
                    }
                }
                when {
                    item != null && directory != null -> SheetActionPair(openFile, openDirectory)
                    item != null -> openFile(Modifier.fillMaxWidth())
                    directory != null -> openDirectory(Modifier.fillMaxWidth())
                }
            }
        }
    }
}
