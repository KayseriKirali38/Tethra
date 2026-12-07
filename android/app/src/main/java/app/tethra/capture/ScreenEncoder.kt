package app.tethra.capture

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer

/**
 * Hardware H.264 encoder fed by a Surface (the VirtualDisplay draws straight into it, no copies).
 * Tuned for latency: no B-frames, CBR, realtime priority, keyframe on demand.
 * Output timestamps are the surface timestamps, i.e. System.nanoTime() base (see Proto.nowUs).
 */
class ScreenEncoder(
    val width: Int,
    val height: Int,
    val fps: Int,
    bitrate: Int,
    iFrameIntervalSec: Int,
    private val listener: Listener,
) {
    interface Listener {
        fun onCodecConfig(csd: ByteArray)
        fun onFrame(data: ByteArray, size: Int, ptsUs: Long, keyframe: Boolean)
        fun onEncoderError(e: Throwable)
    }

    private val codec: MediaCodec = MediaCodec.createByCodecName(pickEncoder())
    val inputSurface: Surface
    @Volatile private var running = true
    private val drainThread: Thread
    @Volatile var bitrate: Int = bitrate
        private set

    init {
        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, width, height).apply {
            setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
            setInteger(MediaFormat.KEY_BIT_RATE, bitrate)
            setInteger(MediaFormat.KEY_FRAME_RATE, fps)
            setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, iFrameIntervalSec)
            // Static screen: still send a frame every 100 ms so the receiver never waits long.
            setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L)
            setInteger(MediaFormat.KEY_PRIORITY, 0) // realtime
            // Drop surplus screen frames before encoding (Bluetooth runs at 20 fps on a 60-90 Hz screen).
            if (Build.VERSION.SDK_INT >= 29) setFloat(MediaFormat.KEY_MAX_FPS_TO_ENCODER, fps.toFloat())
            setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709)
            setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
            if (Build.VERSION.SDK_INT >= 29) {
                setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
            } else {
                setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.AVCProfileBaseline)
                setInteger(MediaFormat.KEY_LEVEL, MediaCodecInfo.CodecProfileLevel.AVCLevel41)
            }
            val caps = codec.codecInfo.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC)
            if (caps.encoderCapabilities?.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR) == true) {
                setInteger(MediaFormat.KEY_BITRATE_MODE, MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
            }
        }
        codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
        inputSurface = codec.createInputSurface()
        codec.start()
        drainThread = Thread(::drain, "tethra-encoder").apply {
            priority = Thread.MAX_PRIORITY
            start()
        }
        Log.i(TAG, "Encoder ${codec.name} ${width}x$height @ $fps fps, $bitrate bps")
    }

    fun requestKeyframe() = setParams { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) }

    fun setBitrate(bps: Int) {
        bitrate = bps
        setParams { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bps) }
    }

    private inline fun setParams(fill: Bundle.() -> Unit) {
        if (!running) return
        try {
            codec.setParameters(Bundle().apply(fill))
        } catch (e: IllegalStateException) {
            Log.w(TAG, "setParameters failed", e)
        }
    }

    private fun drain() {
        val info = MediaCodec.BufferInfo()
        var buf = ByteArray(256 * 1024)
        var configSent = false
        try {
            while (running) {
                val index = codec.dequeueOutputBuffer(info, 100_000)
                when {
                    index == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> {
                        if (!configSent) {
                            csdFromFormat(codec.outputFormat)?.let { listener.onCodecConfig(it); configSent = true }
                        }
                    }
                    index >= 0 -> {
                        val out = codec.getOutputBuffer(index)!!
                        if (info.size > buf.size) buf = ByteArray(info.size + info.size / 2)
                        out.position(info.offset)
                        out.get(buf, 0, info.size)
                        val flags = info.flags
                        codec.releaseOutputBuffer(index, false)

                        if (flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                            if (!configSent) { listener.onCodecConfig(buf.copyOf(info.size)); configSent = true }
                        } else if (info.size > 0) {
                            listener.onFrame(buf, info.size, info.presentationTimeUs, flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0)
                        }
                        if (flags and MediaCodec.BUFFER_FLAG_END_OF_STREAM != 0) break
                    }
                }
            }
        } catch (e: Exception) {
            if (running) listener.onEncoderError(e)
        }
    }

    fun stop() {
        running = false
        drainThread.join(500)
        try { codec.stop() } catch (_: Exception) {}
        codec.release()
        inputSurface.release()
    }

    companion object {
        private const val TAG = "Tethra"

        /** Prefer a hardware AVC encoder; fall back to whatever exists. */
        fun pickEncoder(): String {
            val encoders = MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos
                .filter { it.isEncoder && it.supportedTypes.any { t -> t.equals(MediaFormat.MIMETYPE_VIDEO_AVC, ignoreCase = true) } }
                .filterNot { it.name.endsWith(".secure") }
            val hw = encoders.firstOrNull { isHardware(it) }
            return (hw ?: encoders.first()).name
        }

        private fun isHardware(info: MediaCodecInfo): Boolean =
            if (Build.VERSION.SDK_INT >= 29) info.isHardwareAccelerated
            else !info.name.startsWith("OMX.google.") && !info.name.startsWith("c2.android.")

        /**
         * Largest size not above [maxLongEdge] with the screen's aspect ratio, aligned to 16,
         * that the encoder can realistically sustain at [fps]. Uses the device's measured
         * frame rates (media_codecs_performance.xml) when available: e.g. a Galaxy A15 is
         * rated ~30 fps at 1080p, so a 60 fps stream gets a smaller size instead of stuttering.
         */
        fun pickSize(screenW: Int, screenH: Int, maxLongEdge: Int, fps: Int): Pair<Int, Int> {
            val caps = MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos
                .first { it.name == pickEncoder() }
                .getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC).videoCapabilities!!
            var limit = maxLongEdge
            while (limit >= 320) {
                val scale = minOf(1.0, limit.toDouble() / maxOf(screenW, screenH))
                val w = align16(screenW * scale)
                val h = align16(screenH * scale)
                if (caps.isSizeSupported(w, h) && canSustain(caps, w, h, fps)) return w to h
                limit -= 80
            }
            return align16(screenW / 4.0) to align16(screenH / 4.0)
        }

        private fun canSustain(caps: MediaCodecInfo.VideoCapabilities, w: Int, h: Int, fps: Int): Boolean {
            if (!caps.areSizeAndRateSupported(w, h, fps.toDouble())) return false
            val measured = try { caps.getAchievableFrameRatesFor(w, h) } catch (_: IllegalArgumentException) { null }
                ?: return true // no measurements published: trust the size/rate check
            // Measurements are a range across runs; aim for the middle, not the best case.
            return (measured.lower + measured.upper) / 2 >= fps
        }

        private fun align16(v: Double): Int = maxOf(16, (Math.round(v / 16.0) * 16).toInt())

        private fun csdFromFormat(f: MediaFormat): ByteArray? {
            val sps = f.getByteBuffer("csd-0") ?: return null
            val pps = f.getByteBuffer("csd-1")
            fun ByteBuffer.bytes() = ByteArray(remaining()).also { duplicate().get(it) }
            return sps.bytes() + (pps?.bytes() ?: ByteArray(0))
        }
    }
}
