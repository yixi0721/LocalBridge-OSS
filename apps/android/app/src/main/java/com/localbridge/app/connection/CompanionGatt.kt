package com.localbridge.app.connection

import android.annotation.SuppressLint
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothGatt
import android.bluetooth.BluetoothGattCallback
import android.bluetooth.BluetoothGattCharacteristic
import android.bluetooth.BluetoothProfile
import android.bluetooth.BluetoothStatusCodes
import android.content.Context
import android.os.Handler
import java.util.UUID

/** One connection to the device that the system associated for this request. All callbacks are serialized on main. */
@SuppressLint("MissingPermission") // The controller checks BLUETOOTH_CONNECT before each new workflow.
internal class CompanionGatt(
    private val main: Handler,
    private val service: UUID,
    private val proof: CompanionProof,
    private val complete: (Boolean) -> Unit,
) : BluetoothGattCallback() {
    private var active: BluetoothGatt? = null
    private var closed = false
    private var response: BluetoothGattCharacteristic? = null

    fun start(context: Context, device: BluetoothDevice): Boolean {
        active = runCatching { device.connectGatt(context, false, this, BluetoothDevice.TRANSPORT_LE) }.getOrNull()
        return active != null
    }

    override fun onConnectionStateChange(gatt: BluetoothGatt, status: Int, newState: Int) {
        apply(gatt) {
            status == BluetoothGatt.GATT_SUCCESS && newState == BluetoothProfile.STATE_CONNECTED && gatt.discoverServices()
        }
    }

    override fun onServicesDiscovered(gatt: BluetoothGatt, status: Int) {
        apply(gatt) {
            val found = gatt.getService(service)
            val challenge = found?.getCharacteristic(CompanionWire.challenge)
            response = found?.getCharacteristic(CompanionWire.response)
            status == BluetoothGatt.GATT_SUCCESS && challenge != null && response != null &&
                gatt.writeCharacteristic(challenge, proof.challenge(), BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT) ==
                BluetoothStatusCodes.SUCCESS
        }
    }

    override fun onCharacteristicWrite(gatt: BluetoothGatt, characteristic: BluetoothGattCharacteristic, status: Int) {
        apply(gatt) {
            status == BluetoothGatt.GATT_SUCCESS && characteristic.uuid == CompanionWire.challenge &&
                response?.let { gatt.readCharacteristic(it) } == true
        }
    }

    override fun onCharacteristicRead(gatt: BluetoothGatt, characteristic: BluetoothGattCharacteristic, value: ByteArray, status: Int) {
        main.post {
            if (!closed && active === gatt) {
                finish(status == BluetoothGatt.GATT_SUCCESS && characteristic.uuid == CompanionWire.response && proof.verified(value))
            }
        }
    }

    private fun apply(gatt: BluetoothGatt, action: () -> Boolean) {
        main.post {
            if (!closed && active === gatt && !runCatching(action).getOrDefault(false)) finish(false)
        }
    }

    private fun finish(verified: Boolean) {
        close()
        complete(verified)
    }

    fun close() {
        if (closed) return
        closed = true
        active?.let { gatt ->
            runCatching { gatt.disconnect() }
            runCatching { gatt.close() }
        }
        active = null
    }
}
