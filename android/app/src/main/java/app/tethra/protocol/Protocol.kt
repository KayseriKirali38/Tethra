package app.tethra.protocol

import java.io.DataInputStream
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Wire format from docs/protocol.md. All integers little-endian. */
object Proto {
    const val MAGIC = 0x48544554 // "TETH"
    const val VERSION = 1
    const val HEADER = 8
    const val MAX_PAYLOAD = 8 * 1024 * 1024
    const val FLAG_KEYFRAME = 0x01
    const val CAP_H264 = 0x01
    const val CAP_ACK_FLOW = 0x100
    const val CAP_PAIRING = 0x200
    const val ROLE_SENDER = 1
    const val PLATFORM_ANDROID = 1
    const val CODEC_H264 = 1
    const val SOCKET_NAME = "tethra"
    val RFCOMM_UUID: java.util.UUID = java.util.UUID.fromString("5e7a7e7a-0001-4c3e-9b1d-7e7a7e7a0001")

    const val HELLO = 0x01
    const val CONFIG = 0x02
    const val VIDEO = 0x03
    const val PING = 0x10
    const val PONG = 0x11
    const val REQUEST_KEYFRAME = 0x12
    const val SET_TARGET = 0x13
    const val REPORT = 0x14
    const val ACK = 0x15
    const val PAIR_STATUS = 0x20
    const val PAIR_REQUEST = 0x21
    const val PAIR_RESULT = 0x22
    const val BYE = 0x7F
    const val BYE_PAIRING_DECLINED = 3

    /** Monotonic clock shared by capture timestamps and PONG (CLOCK_MONOTONIC, µs). */
    fun nowUs(): Long = System.nanoTime() / 1000
}

class Message(val type: Int, val flags: Int, val payload: ByteArray)

class ProtocolException(msg: String) : Exception(msg)

private fun le(size: Int): ByteBuffer = ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN)

/** Reads framed messages. Single reader thread. */
class MessageReader(input: InputStream) {
    private val din = DataInputStream(input)
    private val header = ByteArray(Proto.HEADER)

    fun read(): Message {
        din.readFully(header)
        val bb = ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN)
        val type = bb.get(0).toInt() and 0xFF
        val flags = bb.get(1).toInt() and 0xFF
        val length = bb.getInt(4)
        if (length < 0 || length > Proto.MAX_PAYLOAD) throw ProtocolException("bad length $length")
        val payload = ByteArray(length)
        din.readFully(payload)
        return Message(type, flags, payload)
    }
}

/** Writes framed messages. Thread-safe: each message is written atomically. */
class MessageWriter(private val out: OutputStream) {
    private val lock = Any()

    /** Every byte written since connecting (headers included), for ACK flow control. */
    @Volatile var bytesWritten = 0L
        private set

    fun write(type: Int, payload: ByteArray, flags: Int = 0) = write(type, flags, null, payload, 0, payload.size)

    fun write(type: Int, flags: Int, prefix: ByteArray?, body: ByteArray, off: Int, len: Int) {
        val total = (prefix?.size ?: 0) + len
        val h = le(Proto.HEADER).put(type.toByte()).put(flags.toByte()).putShort(0).putInt(total).array()
        synchronized(lock) {
            out.write(h)
            if (prefix != null) out.write(prefix)
            out.write(body, off, len)
            out.flush()
            bytesWritten += Proto.HEADER + total
        }
    }

    fun writeVideo(configId: Int, captureUs: Long, keyframe: Boolean, data: ByteArray, len: Int) {
        val prefix = le(12).putInt(configId).putLong(captureUs).array()
        write(Proto.VIDEO, if (keyframe) Proto.FLAG_KEYFRAME else 0, prefix, data, 0, len)
    }
}

object Codec {
    fun hello(deviceId: ByteArray, name: String): ByteArray {
        require(deviceId.size == 16)
        val n = name.toByteArray(Charsets.UTF_8).let { if (it.size > 200) it.copyOf(200) else it }
        return le(4 + 2 + 1 + 1 + 4 + 16 + 2 + n.size)
            .putInt(Proto.MAGIC).putShort(Proto.VERSION.toShort())
            .put(Proto.ROLE_SENDER.toByte()).put(Proto.PLATFORM_ANDROID.toByte())
            .putInt(Proto.CAP_H264 or Proto.CAP_ACK_FLOW or Proto.CAP_PAIRING).put(deviceId)
            .putShort(n.size.toShort()).put(n).array()
    }

    data class PeerHello(val version: Int, val role: Int, val capabilities: Int, val deviceId: ByteArray, val name: String) {
        /** Stable key for the paired-devices list (hex, locale-independent). */
        val idHex: String get() = deviceId.joinToString("") { "%02x".format(java.util.Locale.ROOT, it) }
    }

    fun parseHello(p: ByteArray): PeerHello {
        val bb = ByteBuffer.wrap(p).order(ByteOrder.LITTLE_ENDIAN)
        if (bb.int != Proto.MAGIC) throw ProtocolException("bad magic")
        val version = bb.short.toInt() and 0xFFFF
        val role = bb.get().toInt()
        bb.get() // platform
        val caps = bb.int
        val id = ByteArray(16).also { bb.get(it) }
        val len = bb.short.toInt() and 0xFFFF
        val name = String(p, bb.position(), len, Charsets.UTF_8)
        return PeerHello(version, role, caps, id, name)
    }

    fun config(id: Int, width: Int, height: Int, rotation: Int, fps: Int, bitrate: Int, csd: ByteArray): ByteArray =
        le(4 + 1 + 2 + 2 + 2 + 2 + 4 + 4 + csd.size)
            .putInt(id).put(Proto.CODEC_H264.toByte())
            .putShort(width.toShort()).putShort(height.toShort()).putShort(rotation.toShort())
            .putShort(fps.toShort()).putInt(bitrate).putInt(csd.size).put(csd).array()

    /** PING (id, receiverSendUs) -> PONG (id, receiverSendUs, senderUs). */
    fun pongFor(ping: ByteArray): ByteArray {
        val bb = ByteBuffer.wrap(ping).order(ByteOrder.LITTLE_ENDIAN)
        val id = bb.int
        val t = bb.long
        return le(20).putInt(id).putLong(t).putLong(Proto.nowUs()).array()
    }

    fun pairStatus(known: Boolean): ByteArray = byteArrayOf(if (known) 1 else 0)
    fun parsePairStatus(p: ByteArray): Boolean = p.isNotEmpty() && p[0].toInt() != 0
    fun pairRequest(code: Int): ByteArray = le(4).putInt(code).array()
    fun parsePairResult(p: ByteArray): Boolean = p.isNotEmpty() && p[0].toInt() != 0

    fun parseAck(p: ByteArray): Long = ByteBuffer.wrap(p).order(ByteOrder.LITTLE_ENDIAN).long

    data class Target(val bitrate: Int, val maxFps: Int, val maxSize: Int)

    fun parseSetTarget(p: ByteArray): Target {
        val bb = ByteBuffer.wrap(p).order(ByteOrder.LITTLE_ENDIAN)
        return Target(bb.int, bb.short.toInt() and 0xFFFF, bb.short.toInt() and 0xFFFF)
    }

    data class Report(val received: Int, val presented: Int, val skipped: Int, val latencyP50: Int, val bytes: Int)

    fun parseReport(p: ByteArray): Report {
        val bb = ByteBuffer.wrap(p).order(ByteOrder.LITTLE_ENDIAN)
        return Report(bb.int, bb.int, bb.int, bb.int, bb.int)
    }
}

