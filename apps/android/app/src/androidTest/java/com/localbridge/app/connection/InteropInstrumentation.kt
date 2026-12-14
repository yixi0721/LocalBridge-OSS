package com.localbridge.app.connection

import android.app.Activity
import android.app.Instrumentation
import android.content.Context
import android.net.ConnectivityManager
import android.os.Bundle
import android.os.SystemClock
import android.util.AtomicFile
import com.localbridge.app.codeProbeMessage
import com.localbridge.app.companionStatusMessage
import java.io.File
import java.net.InetSocketAddress
import java.security.KeyStore
import java.util.UUID

class InteropInstrumentation : Instrumentation() {
    private lateinit var arguments: Bundle
    private val prefix = "localbridge-interop-${UUID.randomUUID()}"
    private val opened = mutableListOf<LanBridge>()
    private val profiles = mutableSetOf<String>()

    override fun onCreate(arguments: Bundle) {
        super.onCreate(arguments)
        this.arguments = arguments
        start()
    }

    override fun onStart() {
        var step = "arguments"
        var result = "ANDROID PASS"
        var findings = ""
        try {
            val scenario = arguments.getString("scenario")
            if (scenario == "code-access") {
                step = "Android notification access"
                val config = targetContext.packageManager.getServiceInfo(VerificationCodeAccess.component(targetContext), 0)
                check(config.permission == "android.permission.BIND_NOTIFICATION_LISTENER_SERVICE" && !config.exported)
                val shouldBeGranted = arguments.getString("granted") == "true"
                waitFor { VerificationCodeAccess.isGranted(targetContext) == shouldBeGranted }
                val smsPackage = VerificationCodeAccess.smsPackage(targetContext)
                arguments.getString("expectedSmsPackage")?.let {
                    step = "default SMS source"
                    check(smsPackage == it.takeUnless { expected -> expected == "none" })
                }
                val sms = if (smsPackage == null) "NO_DEFAULT_SMS" else "DEFAULT_SMS_AVAILABLE"
                findings = "NOTIFICATION_ACCESS_${if (shouldBeGranted) "GRANTED" else "OFF"} $sms PASS"
                return
            }
            if (scenario == "listener-refresh") {
                verifyListenerRefresh { step = "listener lifecycle $it" }
                verifySyntheticNotificationCandidates { step = "notification candidates $it" }
                step = "companion notification status messages"
                check(companionStatusMessage(CompanionPhase.RefreshingNotifications) == "正在连接通知服务…")
                check(companionStatusMessage(CompanionPhase.Active) == "已关联")
                check(companionStatusMessage(CompanionPhase.AwaitingNotificationAccess, false).contains("尚未授权"))
                for (status in listOf(CodeProbeStatus.Disconnected, CodeProbeStatus.NoVisibleText,
                    CodeProbeStatus.NoVisibleDigits, CodeProbeStatus.Unrecognized)) {
                    check(codeProbeMessage(status, true)?.contains("重启手机") == true)
                    check(codeProbeMessage(status, false)?.contains("重启手机") == false)
                }
                check(codeProbeMessage(CodeProbeStatus.Ambiguous, true)?.contains("重启手机") == false)
                findings = "LISTENER_REFRESH_AND_NOTIFICATION_CANDIDATES PASS"
                return
            }
            if (scenario == "file-link-reconnect") {
                step = "preserve incoming file when peer session changes"
                verifyFileReconnect(targetContext, prefix)
                findings = "FILE_LINK_RECONNECT_AND_EXPLICIT_DENIAL PASS"
                return
            }
            if (scenario == "background-online") {
                verifyBackgroundOnline(this, { step = it }, { waitFor(predicate = it) })
                findings = "BACKGROUND_FOREGROUND_SERVICE_SHARED_LEASE_AND_STOP PASS"
                return
            }
            if (scenario == "background-outbound") {
                verifyBackgroundOutbound(this, { step = it }, { waitFor(30_000, it) })
                findings = "BACKGROUND_OUTBOUND_TEXT_AND_FILE PASS"
                return
            }
            val host = arguments.getString("host") ?: error("No Windows address")
            val address = requireNotNull(literalAddress(host))
            val port = requireNotNull(arguments.getString("port")).toInt()
            val discovery = requireNotNull(arguments.getString("discovery")).toInt()
            val windows = requireNotNull(arguments.getString("windows"))
            val hint = arguments.getString("discoveryHost")?.let { listOf(requireNotNull(literalAddress(it))) }
            val qr = "localbridge://pair/v1/$port/$windows/$host"

            if (scenario == "background-pair") {
                step = "pair disposable emulator using the application identity"
                AppLanBridge.acquire(targetContext).use { lease ->
                    val phone = lease.bridge
                    check(phone.snapshot.devices.isEmpty())
                    confirm(phone, windows) { phone.pairFromQr(qr) }
                    val peer = phone.snapshot.devices.single()
                    check(phone.setPermissions(windows, peer.permissions.copy(autoReceive = true, codes = true)))
                }
                findings = "BACKGROUND_TEST_PAIR_AND_PERMISSIONS PASS"
                return
            }

            if (scenario == "files" || scenario == "history" || scenario == "system") {
                findings = runFileInterop(targetContext, prefix, windows, { profile, storage ->
                    profiles.add(profile)
                    val name = "File Interop Android ${profile.uppercase(java.util.Locale.ROOT)}"
                    LanBridge(targetContext, discovery, hint, "$prefix-$profile.json", "$prefix-$profile", name, storage)
                        .also(opened::add)
                }, { bridge -> confirm(bridge) { bridge.pairFromQr(qr) } }, { step = it }, scenario == "history", scenario == "system")
                return
            }

            fun phone(profile: String, name: String): LanBridge {
                profiles.add(profile)
                return LanBridge(targetContext, discovery, hint, "$prefix-$profile.json", "$prefix-$profile", name)
                    .also(opened::add)
            }

            if (scenario == "companion") {
                step = "companion Windows pairing"
                val restart = { phone("companion", "Companion Interop Android") }
                val device = restart()
                confirm(device, windows) { device.pairFromQr(qr) }
                findings = verifyCompanionInterop(targetContext, device, restart, windows,
                    File(targetContext.noBackupFilesDir, "$prefix-policy.json"), ::runOnMainSync,
                    { waitFor(predicate = it) }, { step = it })
                return
            }

            if (scenario == "codes") {
                val other = requireNotNull(arguments.getString("windowsB"))
                val otherPort = requireNotNull(arguments.getString("portB")).toInt()
                val otherQr = "localbridge://pair/v1/$otherPort/$other/$host"
                val codePhone = { phone("codes", "Code Interop Android") }
                val phone = codePhone()
                findings = runCodeInterop(targetContext, "$prefix-codes.json", phone, codePhone, windows, other,
                    { confirm(phone, windows) { phone.pairFromQr(qr) } },
                    { confirm(phone, other) { phone.pairFromQr(otherQr) } }, ::runOnMainSync, { step = it }, ::waitFor)
                return
            }

            step = "reject unpaired resume"
            profiles.add("unknown")
            val unknown = DeviceIdentity("$prefix-unknown")
            val endpoint = Endpoint(windows, address, port)
            val manager = targetContext.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
            val route = checkNotNull(LanRoute.available(manager).destinations(listOf(endpoint)).firstOrNull()).route
            route.openTcpSocket().use { socket ->
                socket.connect(InetSocketAddress(address, port), 4_000)
                socket.soTimeout = 8_000
                unknown.wrap(socket, endpoint).use { tls ->
                    tls.startHandshake()
                    check(tls.session.protocol == "TLSv1.2" || tls.session.protocol == "TLSv1.3")
                    val channel = Channel(tls)
                    channel.write(Packet("resume", value = "1".repeat(64)))
                    check(channel.read().t == "revoked")
                }
            }

            step = "invalid QR syntax"
            phone("windows-reject", "Interop Windows Reject").use { rejected ->
                check(!rejected.pairFromQr("localbridge:preview") && rejected.snapshot.issue == "invalidQr")
                step = "start QR pairing with mismatched certificate"
                check(rejected.pairFromQr(qr.replace(windows, "0".repeat(64))))
                step = "wait for QR pairing with mismatched certificate to finish"
                waitFor { !rejected.snapshot.pairing }
                step = "reject mismatched TLS identity (observed ${rejected.snapshot.issue})"
                check(rejected.snapshot.issue == "identity")

                step = "Windows decline"
                check(rejected.pairFromQr(qr))
                waitFor { !rejected.snapshot.pairing }
                check(rejected.snapshot.devices.isEmpty())
            }

            step = "Android decline"
            phone("android-reject", "Interop Android Reject").use { rejected ->
                check(rejected.pairFromQr(qr))
                waitFor { rejected.snapshot.prompt != null }
                SystemClock.sleep(150)
                check(rejected.respondToPairing(checkNotNull(rejected.snapshot.prompt).requestId, false))
                waitFor { !rejected.snapshot.pairing }
                check(rejected.snapshot.devices.isEmpty())
            }

            step = "discovery and QR pairing"
            val a = phone("a", "Interop Android A")
            a.setPairingOpen(true)
            waitFor { a.snapshot.nearby.any { it.id == windows } }
            confirm(a) { a.pairFromQr(qr) }

            step = "Windows invitation and nearby pairing"
            val b = phone("b", "Interop Android B")
            b.setPairingOpen(true)
            waitFor { b.snapshot.invitation?.id == windows }
            confirm(b) { b.pairNearby(windows) }

            step = "permission isolation"
            check(a.snapshot.devices.single().permissions == DevicePermissions())
            check(b.snapshot.devices.single().permissions == DevicePermissions())
            check(a.setPermissions(windows, DevicePermissions(autoReceive = true)))
            check(a.rename(windows, "Interop PC Renamed"))
            check(b.snapshot.devices.single().permissions == DevicePermissions())

            step = "disconnect and reconnect from persisted pairing"
            val aId = a.id
            a.close()
            // Some emulator paths do not forward the close. Let Windows observe its 12-second read deadline.
            SystemClock.sleep(13_500)
            val restored = phone("a", "Interop Android A")
            check(restored.id == aId)
            waitFor { restored.snapshot.devices.singleOrNull()?.online == true }
            check(restored.snapshot.devices.single().name == "Interop PC Renamed")
            check(restored.snapshot.devices.single().permissions == DevicePermissions(autoReceive = true))

            step = "receive revocation from Windows"
            waitFor { restored.snapshot.devices.isEmpty() }
            step = "propagate Android revocation to Windows"
            check(b.snapshot.devices.single().online)
            check(b.unpair(windows) && b.snapshot.devices.isEmpty())
            waitFor {
                !File(targetContext.noBackupFilesDir, "$prefix-b.json").readText().contains("\"revoked\":true")
            }
        } catch (error: Exception) {
            result = "ANDROID FAIL $step (${error.javaClass.simpleName})"
        } finally {
            opened.forEach { it.close() }
            val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            profiles.forEach {
                AtomicFile(File(targetContext.noBackupFilesDir, "$prefix-$it.json")).delete()
                AtomicFile(File(targetContext.noBackupFilesDir, "$prefix-$it.json-companion-v1.json")).delete()
                store.deleteEntry("$prefix-$it")
                File(targetContext.noBackupFilesDir, "$prefix-$it.json-transfers").deleteRecursively()
                File(targetContext.noBackupFilesDir, "$prefix-$it.json-texts").deleteRecursively()
            }
            finish(if (result == "ANDROID PASS") Activity.RESULT_OK else Activity.RESULT_CANCELED,
                Bundle().apply { putString("result", result); if (findings.isNotEmpty()) putString("checks", findings) })
        }
    }

    private fun confirm(phone: LanBridge, peer: String? = null, begin: () -> Boolean) {
        check(begin())
        waitFor { phone.snapshot.prompt != null }
        val prompt = checkNotNull(phone.snapshot.prompt)
        check(prompt.code.length == 6 && prompt.code.all(Char::isDigit))
        check(phone.respondToPairing(prompt.requestId, true))
        waitFor { if (peer == null) phone.snapshot.devices.singleOrNull()?.online == true else
            phone.snapshot.devices.any { it.id == peer && it.online } }
    }

    private fun waitFor(timeout: Long = 12_000, predicate: () -> Boolean) {
        val end = SystemClock.elapsedRealtime() + timeout
        while (!predicate()) {
            if (SystemClock.elapsedRealtime() >= end) throw IllegalStateException("Timed out")
            SystemClock.sleep(40)
        }
    }
}
