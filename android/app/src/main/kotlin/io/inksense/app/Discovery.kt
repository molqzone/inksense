package io.inksense.app

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.SystemClock
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.collections.immutable.toImmutableList
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.awaitClose
import kotlinx.coroutines.flow.callbackFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import timber.log.Timber
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.SocketTimeoutException
import java.util.concurrent.ConcurrentHashMap
import javax.inject.Inject

class Discovery
@Inject
constructor(
    @ApplicationContext private val context: Context,
) {
    @Suppress("DEPRECATION")
    fun hosts() = callbackFlow {
        val nsd = context.getSystemService(NsdManager::class.java)
        val lock =
            context
                .getSystemService(WifiManager::class.java)
                ?.createMulticastLock("InkSense discovery")
        runCatching { lock?.acquire() }
        val services = ConcurrentHashMap<String, Host>()
        val beacons = ConcurrentHashMap<String, Pair<Host, Long>>()

        fun publish() {
            val found =
                (services.values + beacons.values.map { it.first })
                    .distinctBy { it.address }
                    .sortedBy { it.name }
                    .toImmutableList()
            trySend(found)
        }
        val listener =
            object : NsdManager.DiscoveryListener {
                override fun onDiscoveryStarted(type: String) = Unit

                override fun onDiscoveryStopped(type: String) = Unit

                override fun onStartDiscoveryFailed(
                    type: String,
                    error: Int,
                ) = Unit

                override fun onStopDiscoveryFailed(
                    type: String,
                    error: Int,
                ) = Unit

                override fun onServiceFound(info: NsdServiceInfo) {
                    nsd?.resolveService(
                        info,
                        object : NsdManager.ResolveListener {
                            override fun onResolveFailed(
                                serviceInfo: NsdServiceInfo,
                                error: Int,
                            ) = Unit

                            override fun onServiceResolved(resolved: NsdServiceInfo) {
                                val addr = resolved.host ?: return
                                if (addr !is Inet4Address || !addr.isSiteLocalAddress || resolved.port != 19527) return
                                services[info.serviceName] = Host(info.serviceName, addr.hostAddress ?: return)
                                publish()
                            }
                        },
                    )
                }

                override fun onServiceLost(info: NsdServiceInfo) {
                    services.remove(info.serviceName)
                    publish()
                }
            }
        runCatching { nsd?.discoverServices("_inksense._udp.", NsdManager.PROTOCOL_DNS_SD, listener) }
        val receive =
            launch(Dispatchers.IO) {
                try {
                    DatagramSocket(19529).use { socket ->
                        socket.soTimeout = 1000
                        val packet = DatagramPacket(ByteArray(512), 512)
                        while (isActive) {
                            packet.length = packet.data.size
                            val got =
                                try {
                                    socket.receive(packet)
                                    true
                                } catch (_: SocketTimeoutException) {
                                    false
                                }
                            val now = SystemClock.elapsedRealtime()
                            if (got && packet.address.isSiteLocalAddress) {
                                val line = packet.data.decodeToString(0, packet.length)
                                val address = packet.address.hostAddress ?: continue
                                if (line.startsWith("ISKP1|19527|")) {
                                    val name = line.substringAfterLast('|').trim().take(64)
                                    if (name.isNotEmpty()) beacons[address] = Host(name, address) to now
                                }
                            }
                            beacons.entries.removeIf { now - it.value.second > 7000 }
                            publish()
                        }
                    }
                } catch (e: IOException) {
                    Timber.w(e, "UDP discovery unavailable")
                }
            }
        awaitClose {
            receive.cancel()
            runCatching { nsd?.stopServiceDiscovery(listener) }
            if (lock?.isHeld == true) lock.release()
        }
    }
}
