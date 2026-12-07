package app.tethra.capture

import android.util.Log
import app.tethra.protocol.Codec
import app.tethra.protocol.MessageReader
import app.tethra.protocol.MessageWriter
import app.tethra.protocol.Proto
import java.io.Closeable
import java.io.InputStream
import java.io.OutputStream
import java.util.ArrayDeque
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

/** What the session needs from the capture side (VirtualDisplay owner). */
interface CaptureHost {
    /** Current capture geometry: encoded width/height and phone rotation in degrees. */
    fun geometry(): Geometry
    /** Point the VirtualDisplay at this encoder (or null to pause), resizing it first. */
    fun attach(encoder: ScreenEncoder?)
}

data class Geometry(val width: Int, val height: Int, val rotation: Int)

/**
 * Per-transport stream settings. Bitrate adapts between [minBitrate] and [maxBitrate] so that
 * capture-to-socket delay stays under [maxSendDelayMs].
 */
data class StreamSettings(
    val maxLongEdge: Int,
    val fps: Int,
    val bitrate: Int,
    val iFrameIntervalSec: Int,
    val minBitrate: Int,
    val maxBitrate: Int,
    val maxSendDelayMs: Int,
    /** Queue age that triggers "drop to the next keyframe". */
    val maxBacklogMs: Int,
)

/**
 * One connected receiver. Owns the encoder for as long as the receiver is connected.
 * Threads: reader (control messages), encoder drain (produces frames), sender (writes frames).
 *
 * Low-latency rule (docs/protocol.md): never drop single P-frames. If the send queue holds more
 * than [MAX_BACKLOG_US] of video, drop everything queued up to the next keyframe and force one.
 */
class Session(
    input: InputStream,
    output: OutputStream,
    private val closeable: Closeable,
    private val host: CaptureHost,
    private val settings: StreamSettings,
    private val deviceId: ByteArray,
    private val deviceName: String,
    private val events: Events,
) : ScreenEncoder.Listener {

    interface Events {
        fun onStreaming(peerName: String, width: Int, height: Int)
        fun onReport(latencyMs: Int, fps: Int, bitrate: Int)
        /** Is this PC (device id, hex) in our paired list? */
        fun isPaired(peerId: String): Boolean
        /** New PC: show [code] until the user accepts or declines it on the PC. */
        fun onPairingCode(peerName: String, code: Int)
        /** Pairing accepted, or a known PC connected again. */
        fun onPaired(peerId: String, peerName: String)
    }

    /** The PC user declined (or ignored) the pairing request. */
    class PairingDeclined : Exception("pairing declined")

    private val reader = MessageReader(input)
    private val writer = MessageWriter(output)

    private sealed class Out {
        class Config(val payload: ByteArray) : Out()
        class Frame(val configId: Int, val data: ByteArray, val ptsUs: Long, val key: Boolean) : Out()
    }

    private val lock = ReentrantLock()
    private val notEmpty = lock.newCondition()
    private val queue = ArrayDeque<Out>()
    @Volatile private var closed = false
    private var dropUntilKey = false
    private var lastForcedKeyUs = 0L
    @Volatile private var ackFlow = false
    @Volatile private var bytesAcked = 0L

    @Volatile private var encoder: ScreenEncoder? = null
    @Volatile private var currentBitrate = settings.bitrate
    private val rate = RateController(settings)
    @Volatile private var configId = 0
    private var geometry = Geometry(0, 0, 0)
    var peerName: String = ""
        private set

    /** Blocks until the receiver disconnects. */
    fun run() {
        try {
            writer.write(Proto.HELLO, Codec.hello(deviceId, deviceName))
            val first = reader.read()
            if (first.type != Proto.HELLO) throw IllegalStateException("expected HELLO")
            val peer = Codec.parseHello(first.payload)
            peerName = peer.name
            ackFlow = peer.capabilities and Proto.CAP_ACK_FLOW != 0
            if (peer.capabilities and Proto.CAP_PAIRING == 0) throw IllegalStateException("receiver can't pair")

            // Nothing about the screen leaves the phone until this PC is paired.
            pair(peer)

            startEncoder()
            val sender = Thread(::sendLoop, "tethra-sender").apply { priority = Thread.MAX_PRIORITY; start() }
            try {
                readLoop()
            } finally {
                close()
                sender.join(500)
            }
        } finally {
            close()
        }
    }

    /**
     * docs/protocol.md "Pairing": both sides say whether they know each other. Unless both do,
     * the phone shows a random 6-digit code, the PC shows the same code and the user accepts it
     * on the PC. Blocks (no timeout of its own: the PC gives up after a minute and says BYE).
     */
    private fun pair(peer: Codec.PeerHello) {
        val known = events.isPaired(peer.idHex)
        writer.write(Proto.PAIR_STATUS, Codec.pairStatus(known))
        val peerKnows = Codec.parsePairStatus(readUntil(Proto.PAIR_STATUS).payload)
        if (known && peerKnows) {
            events.onPaired(peer.idHex, peer.name)
            return
        }
        val code = java.security.SecureRandom().nextInt(1_000_000)
        events.onPairingCode(peer.name, code)
        writer.write(Proto.PAIR_REQUEST, Codec.pairRequest(code))
        if (!Codec.parsePairResult(readUntil(Proto.PAIR_RESULT).payload)) throw PairingDeclined()
        events.onPaired(peer.idHex, peer.name)
    }

    /** Reads until [type], skipping anything else. BYE in between ends the session. */
    private fun readUntil(type: Int): app.tethra.protocol.Message {
        while (true) {
            val m = reader.read()
            if (m.type == type) return m
            if (m.type == Proto.BYE) {
                if (m.payload.isNotEmpty() && m.payload[0].toInt() == Proto.BYE_PAIRING_DECLINED) throw PairingDeclined()
                throw java.io.EOFException("receiver said BYE")
            }
        }
    }

    /** Called when the phone rotates: new encoder + new CONFIG on the same connection. */
    fun restartEncoder() {
        if (closed) return
        synchronized(this) {
            val old = encoder
            encoder = null
            host.attach(null)
            old?.stop()
            startEncoder()
        }
    }

    @Synchronized
    private fun startEncoder() {
        geometry = host.geometry()
        configId++
        val enc = ScreenEncoder(geometry.width, geometry.height, settings.fps, currentBitrate, settings.iFrameIntervalSec, this)
        encoder = enc
        host.attach(enc)
        events.onStreaming(peerName, geometry.width, geometry.height)
    }

    private fun readLoop() {
        while (!closed) {
            val m = reader.read()
            when (m.type) {
                Proto.PING -> writer.write(Proto.PONG, Codec.pongFor(m.payload))
                Proto.REQUEST_KEYFRAME -> encoder?.requestKeyframe()
                Proto.SET_TARGET -> {
                    val t = Codec.parseSetTarget(m.payload)
                    if (t.bitrate > 0) encoder?.setBitrate(t.bitrate)
                }
                Proto.REPORT -> {
                    val r = Codec.parseReport(m.payload)
                    events.onReport(r.latencyP50, r.presented, currentBitrate)
                }
                Proto.ACK -> lock.withLock {
                    bytesAcked = Codec.parseAck(m.payload)
                    notEmpty.signalAll()
                }
                Proto.BYE -> return
                else -> Unit // unknown: ignore
            }
        }
    }

    // --- encoder callbacks (encoder drain thread) ---

    override fun onCodecConfig(csd: ByteArray) {
        val g = geometry
        val payload = Codec.config(configId, g.width, g.height, g.rotation, settings.fps, currentBitrate, csd)
        enqueue(Out.Config(payload))
    }

    override fun onFrame(data: ByteArray, size: Int, ptsUs: Long, keyframe: Boolean) {
        val frame = Out.Frame(configId, data.copyOf(size), ptsUs, keyframe)
        lock.withLock {
            if (dropUntilKey) {
                if (!keyframe) return
                dropUntilKey = false
            }
            queue.addLast(frame)
            val oldest = queue.firstOrNull { it is Out.Frame } as Out.Frame?
            val now = Proto.nowUs()
            if (oldest != null && ptsUs - oldest.ptsUs > settings.maxBacklogMs * 1000L &&
                now - lastForcedKeyUs > MIN_FORCED_KEY_GAP_US
            ) {
                // Link can't keep up: skip ahead to a fresh keyframe instead of building delay.
                // Rate-limited: on a slow link the keyframe itself takes a while to send.
                queue.removeAll { it is Out.Frame }
                dropUntilKey = true
                lastForcedKeyUs = now
                encoder?.requestKeyframe()
            }
            notEmpty.signal()
        }
    }

    override fun onEncoderError(e: Throwable) {
        Log.e(TAG, "encoder failed", e)
        close()
    }

    /** Bytes in flight (sent, not yet acknowledged) stay under ~maxSendDelay worth of bitrate. */
    private fun linkHasRoom(): Boolean {
        if (!ackFlow) return true
        val inFlight = writer.bytesWritten - bytesAcked
        if (inFlight <= 0) return true // always allow one frame, however big
        val window = maxOf(16_384L, currentBitrate.toLong() / 8 * settings.maxSendDelayMs / 1000)
        return inFlight < window
    }

    private fun enqueue(o: Out) = lock.withLock {
        queue.addLast(o)
        notEmpty.signal()
    }

    private fun sendLoop() {
        try {
            while (!closed) {
                val next = lock.withLock {
                    // Wait for work, and (with ACK flow control) for room on the link.
                    while (!closed && (queue.isEmpty() || !linkHasRoom())) {
                        notEmpty.await(50, java.util.concurrent.TimeUnit.MILLISECONDS)
                    }
                    queue.pollFirst()
                } ?: break
                when (next) {
                    is Out.Config -> writer.write(Proto.CONFIG, next.payload)
                    is Out.Frame -> {
                        writer.writeVideo(next.configId, next.ptsUs, next.key, next.data, next.data.size)
                        rate.onSent(Proto.nowUs() - next.ptsUs)?.let { newRate ->
                            currentBitrate = newRate
                            encoder?.setBitrate(newRate)
                            Log.i(TAG, "bitrate -> ${newRate / 1000} kbps")
                        }
                    }
                }
            }
        } catch (e: Exception) {
            if (!closed) Log.i(TAG, "send failed: ${e.message}")
            close()
        }
    }

    fun close() {
        if (closed) return
        closed = true
        lock.withLock { notEmpty.signalAll() }
        synchronized(this) {
            host.attach(null)
            encoder?.stop()
            encoder = null
        }
        try { closeable.close() } catch (_: Exception) {}
    }

    companion object {
        private const val TAG = "Tethra"
        const val MIN_FORCED_KEY_GAP_US = 3_000_000L
    }
}

/**
 * Adaptive bitrate from one signal: how long a frame takes from capture until it is fully
 * written to the link. Above the target the link is backing up (Bluetooth congestion, busy USB):
 * cut bitrate by 30% at once. Comfortably below it for a while: raise 15%.
 */
class RateController(private val s: StreamSettings) {
    private var bitrate = s.bitrate
    private var windowStartUs = Proto.nowUs()
    private var sumUs = 0L
    private var count = 0
    private var lastChangeUs = 0L

    /** Returns a new bitrate when it should change, else null. */
    fun onSent(sendDelayUs: Long): Int? {
        sumUs += sendDelayUs
        count++
        val now = Proto.nowUs()
        if (now - windowStartUs < 500_000) return null

        val avgMs = sumUs / count / 1000
        windowStartUs = now; sumUs = 0; count = 0
        val target = s.maxSendDelayMs
        val next = when {
            avgMs > target -> (bitrate * 0.7).toInt()
            avgMs < target / 2 && now - lastChangeUs > 2_000_000 -> (bitrate * 1.15).toInt()
            else -> return null
        }.coerceIn(s.minBitrate, s.maxBitrate)
        if (next == bitrate) return null
        bitrate = next
        lastChangeUs = now
        return next
    }
}
