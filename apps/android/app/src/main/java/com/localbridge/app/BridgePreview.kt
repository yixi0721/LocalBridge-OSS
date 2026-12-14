package com.localbridge.app

internal data class BridgeDevice(val name: String, val online: Boolean, val id: String = name)
internal data class BridgeTransfer(val name: String, val detail: String, val done: Boolean)

internal enum class HomeScenario(val label: String) {
    Unpaired("未配对"), Offline("全部离线"), Single("单台在线"),
    Multiple("多台在线"), Transferring("传输中");

    fun devices(): List<BridgeDevice> = when (this) {
        Unpaired -> emptyList()
        Offline -> listOf(BridgeDevice("演示电脑", false), BridgeDevice("演示笔记本", false))
        Multiple -> listOf(BridgeDevice("演示电脑", true), BridgeDevice("演示笔记本", true))
        Single, Transferring -> listOf(BridgeDevice("演示电脑", true))
    }
}
