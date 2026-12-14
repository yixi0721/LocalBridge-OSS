package com.localbridge.app.connection

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.AtomicFile
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.net.Socket
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.Principal
import java.security.PrivateKey
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.security.spec.ECGenParameterSpec
import java.util.Calendar
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509ExtendedKeyManager
import javax.net.ssl.X509TrustManager
import javax.security.auth.x500.X500Principal

internal data class DevicePermissions(
    val files: Boolean = true,
    val autoReceive: Boolean = false,
    val text: Boolean = true,
    val codes: Boolean = false,
)

internal data class SavedDevice(
    val id: String,
    val name: String,
    val association: String,
    val endpoint: Endpoint,
    val permissions: DevicePermissions = DevicePermissions(),
    val revoked: Boolean = false,
)

internal class DeviceTrust(file: File) {
    private val store = AtomicFile(file)
    var devices: Map<String, SavedDevice> = read().let { saved ->
        // Earlier builds could enable the unused code toggle on multiple computers.
        if (saved.values.count { !it.revoked && it.permissions.codes } < 2) saved
        else saved.mapValues { (_, device) -> device.withoutCodes() }
    }
        private set

    val codeTarget: SavedDevice? get() = devices.values.firstOrNull { !it.revoked && it.permissions.codes }

    fun put(device: SavedDevice) {
        val next = devices + (device.id to device)
        save(if (!device.revoked && device.permissions.codes) {
            next.mapValues { (id, peer) -> if (id == device.id) peer else peer.withoutCodes() }
        } else next)
    }

    private fun SavedDevice.withoutCodes() = if (permissions.codes) copy(permissions = permissions.copy(codes = false)) else this

    fun remove(id: String) {
        if (id in devices) save(devices - id)
    }

    private fun read(): Map<String, SavedDevice> {
        val bytes = try { store.readFully() } catch (_: FileNotFoundException) { return emptyMap() }
        val data = JSONArray(bytes.toString(Charsets.UTF_8))
        return buildMap {
            for (index in 0 until data.length()) {
                val item = data.getJSONObject(index)
                val id = item.getString("id")
                val host = literalAddress(item.getString("host"))
                val port = item.getInt("port")
                val association = item.getString("association")
                val name = LanWire.name(item.getString("name"))
                if (!LanWire.isId(id) || !LanWire.isId(association) || host == null || port !in 1..65535 || name == null) {
                    throw IOException("Invalid LocalBridge device record")
                }
                put(id, SavedDevice(id, name, association, Endpoint(id, host, port), DevicePermissions(
                    files = item.getBoolean("files"), autoReceive = item.getBoolean("autoReceive"),
                    text = item.getBoolean("text"), codes = item.getBoolean("codes"),
                ), item.getBoolean("revoked")))
            }
        }
    }

    private fun save(next: Map<String, SavedDevice>) {
        val data = JSONArray(next.values.map { device ->
            JSONObject().apply {
                put("id", device.id)
                put("name", device.name)
                put("association", device.association)
                put("host", device.endpoint.address.hostAddress)
                put("port", device.endpoint.port)
                put("files", device.permissions.files)
                put("autoReceive", device.permissions.autoReceive)
                put("text", device.permissions.text)
                put("codes", device.permissions.codes)
                put("revoked", device.revoked)
            }
        }).toString().toByteArray(Charsets.UTF_8)
        val stream = store.startWrite()
        try {
            stream.write(data)
            stream.fd.sync()
            store.finishWrite(stream)
        } catch (error: IOException) {
            store.failWrite(stream)
            throw error
        }
        devices = next
    }
}

internal class DeviceIdentity(private val alias: String) {
    private val entry: KeyStore.PrivateKeyEntry = load()
    private val certificate = entry.certificate as X509Certificate
    val id: String = LanWire.identity(certificate.encoded)

    private fun load(): KeyStore.PrivateKeyEntry {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        if (!store.containsAlias(alias)) {
            val beginning = Calendar.getInstance().apply { add(Calendar.DAY_OF_YEAR, -1) }.time
            val expiration = Calendar.getInstance().apply { add(Calendar.YEAR, 10) }.time
            val settings = KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_SIGN)
                .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                // Conscrypt signs a digest it has already calculated during TLS authentication.
                .setDigests(KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256, KeyProperties.DIGEST_SHA384, KeyProperties.DIGEST_SHA512)
                .setCertificateSubject(X500Principal("CN=LocalBridge"))
                .setCertificateNotBefore(beginning)
                .setCertificateNotAfter(expiration)
                .build()
            KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
                initialize(settings)
                generateKeyPair()
            }
        }
        return store.getEntry(alias, null) as KeyStore.PrivateKeyEntry
    }

    fun wrap(socket: Socket, endpoint: Endpoint): SSLSocket {
        val keyManager = object : X509ExtendedKeyManager() {
            override fun getClientAliases(keyType: String?, issuers: Array<out Principal>?): Array<String>? =
                if (keyType == "EC" || keyType?.startsWith("EC_") == true) arrayOf(alias) else null
            override fun chooseClientAlias(keyTypes: Array<out String>?, issuers: Array<out Principal>?, socket: Socket?): String? =
                keyTypes?.firstNotNullOfOrNull { getClientAliases(it, issuers)?.first() }
            override fun getServerAliases(type: String?, issuers: Array<out Principal>?): Array<String>? = null
            override fun chooseServerAlias(type: String?, issuers: Array<out Principal>?, socket: Socket?): String? = null
            override fun getCertificateChain(candidate: String?): Array<X509Certificate>? = if (candidate == alias) arrayOf(certificate) else null
            override fun getPrivateKey(candidate: String?): PrivateKey? = if (candidate == alias) entry.privateKey else null
        }
        val verifier = object : X509TrustManager {
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                throw CertificateException("LocalBridge uses Android as TLS client")
            }
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                val leaf = chain?.firstOrNull() ?: throw CertificateException("Missing LocalBridge identity")
                leaf.checkValidity()
                if (LanWire.identity(leaf.encoded) != endpoint.id) throw CertificateException("LocalBridge identity mismatch")
            }
        }
        val tls = SSLContext.getInstance("TLS").apply { init(arrayOf(keyManager), arrayOf(verifier), null) }
        return (tls.socketFactory.createSocket(socket, "localbridge.local", endpoint.port, true) as SSLSocket).apply {
            enabledProtocols = supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
        }
    }
}
