package app.tethra

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothServerSocket
import android.content.pm.PackageManager
import java.io.Closeable
import java.io.InputStream
import java.io.OutputStream
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.graphics.Point
import android.hardware.display.DisplayManager
import android.hardware.display.VirtualDisplay
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.net.LocalServerSocket
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.provider.Settings
import android.util.Log
import android.view.Display
import app.tethra.capture.CaptureHost
import app.tethra.capture.Geometry
import app.tethra.capture.ScreenEncoder
import app.tethra.capture.Session
import app.tethra.capture.StreamSettings
import app.tethra.protocol.Proto
import java.io.IOException
import java.util.UUID

/**
 * Foreground service that owns the screen capture. While running it listens on the abstract
 * local socket "tethra"; the Windows app reaches it through adb over the USB cable.
 * Video only: no audio is ever captured.
 */
class ShareService : Service(), CaptureHost {

    private lateinit var projection: MediaProjection
    private var virtualDisplay: VirtualDisplay? = null
    private var server: LocalServerSocket? = null
    private var btServer: BluetoothServerSocket? = null
    private val acceptThreads = mutableListOf<Thread>()
    @Volatile private var session: Session? = null
    private var sessionTransport = ShareState.Transport.Cable
    private val sessionLock = Any()
    @Volatile private var stopping = false
    private val main = Handler(Looper.getMainLooper())
    private lateinit var displayManager: DisplayManager
    private var lastRotation = -1

    // Presets per transport and quality choice (read when sharing starts).
    // Cable: Auto = as sharp as the encoder sustains at 60 fps. Smooth = smaller, always 60.
    // Sharp = full resolution at 30 fps with more bits.
    private var cableSettings = cablePreset(Prefs.Quality.Auto)
    private var bluetoothSettings = bluetoothPreset(Prefs.Quality.Auto)

    private fun cablePreset(q: Prefs.Quality) = when (q) {
        Prefs.Quality.Auto -> StreamSettings(1920, 60, 8_000_000, 2, 2_000_000, 12_000_000, 80, 200)
        Prefs.Quality.Smooth -> StreamSettings(1280, 60, 6_000_000, 2, 2_000_000, 8_000_000, 80, 200)
        Prefs.Quality.Sharp -> StreamSettings(2560, 30, 12_000_000, 2, 4_000_000, 16_000_000, 100, 250)
    }

    // Bluetooth Classic carries ~0.1–1.5 Mbps. Keep frames small and few so nothing queues.
    private fun bluetoothPreset(q: Prefs.Quality) = when (q) {
        Prefs.Quality.Auto -> StreamSettings(720, 15, 450_000, 10, 100_000, 1_500_000, 200, 1000)
        Prefs.Quality.Smooth -> StreamSettings(480, 20, 350_000, 10, 100_000, 1_000_000, 200, 1000)
        Prefs.Quality.Sharp -> StreamSettings(960, 8, 600_000, 10, 150_000, 1_500_000, 250, 1200)
    }

    @Volatile private var activeSettings = cableSettings

    override fun onBind(intent: Intent?): IBinder? = null

    override fun attachBaseContext(base: Context) = super.attachBaseContext(Prefs.wrap(base))

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopSelf()
            return START_NOT_STICKY
        }
        if (::projection.isInitialized) return START_NOT_STICKY

        val resultCode = intent?.getIntExtra(EXTRA_RESULT_CODE, Activity.RESULT_CANCELED) ?: Activity.RESULT_CANCELED
        @Suppress("DEPRECATION")
        val data: Intent? = intent?.getParcelableExtra(EXTRA_DATA)
        if (resultCode != Activity.RESULT_OK || data == null) {
            stopSelf()
            return START_NOT_STICKY
        }

        // Must be in the foreground (with the mediaProjection type) before getMediaProjection().
        val notification = buildNotification()
        if (Build.VERSION.SDK_INT >= 29) {
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        } else {
            startForeground(NOTIFICATION_ID, notification)
        }

        val mpm = getSystemService(MediaProjectionManager::class.java)
        projection = mpm.getMediaProjection(resultCode, data) ?: run { stopSelf(); return START_NOT_STICKY }
        projection.registerCallback(object : MediaProjection.Callback() {
            override fun onStop() { stopSelf() } // user revoked it from the system UI
        }, main)

        displayManager = getSystemService(DisplayManager::class.java)
        displayManager.registerDisplayListener(displayListener, main)
        lastRotation = defaultDisplay().rotation

        val g = geometry()
        virtualDisplay = projection.createVirtualDisplay(
            "Tethra", g.width, g.height, resources.displayMetrics.densityDpi,
            DisplayManager.VIRTUAL_DISPLAY_FLAG_AUTO_MIRROR, null, null, main,
        )

        val quality = Prefs.quality(this)
        cableSettings = cablePreset(quality)
        bluetoothSettings = bluetoothPreset(quality)
        activeSettings = cableSettings
        startServer()
        ShareState.set(ShareState.Waiting)
        return START_NOT_STICKY
    }

    /** Listens on USB (adb abstract socket) and, if allowed, Bluetooth RFCOMM. First receiver wins. */
    private fun startServer() {
        val connection = Prefs.connection(this)
        if (connection != Prefs.Connection.Cable) {
            startBluetoothServer()
            // Bluetooth switched on after sharing started: start listening then.
            val filter = android.content.IntentFilter(android.bluetooth.BluetoothAdapter.ACTION_STATE_CHANGED)
            if (Build.VERSION.SDK_INT >= 33) registerReceiver(btStateReceiver, filter, RECEIVER_NOT_EXPORTED)
            else registerReceiver(btStateReceiver, filter)
            btReceiverRegistered = true
        }
        if (connection == Prefs.Connection.Bluetooth) return

        val s = try {
            LocalServerSocket(Proto.SOCKET_NAME)
        } catch (e: IOException) {
            Log.e(TAG, "cannot listen", e)
            ShareState.set(ShareState.Failed(e.message ?: "socket"))
            stopSelf()
            return
        }
        server = s
        acceptLoop("tethra-usb") {
            val socket = s.accept()
            Triple(socket.inputStream, socket.outputStream, socket as Closeable)
        }.let { serve -> serve(ShareState.Transport.Cable) }
    }

    private var btReceiverRegistered = false
    private val btStateReceiver = object : android.content.BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            val state = intent.getIntExtra(android.bluetooth.BluetoothAdapter.EXTRA_STATE, -1)
            when (state) {
                android.bluetooth.BluetoothAdapter.STATE_ON -> if (btServer == null && !stopping) startBluetoothServer()
                android.bluetooth.BluetoothAdapter.STATE_TURNING_OFF -> {
                    try { btServer?.close() } catch (_: IOException) {}
                    btServer = null
                }
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun startBluetoothServer() {
        if (Build.VERSION.SDK_INT >= 31 &&
            checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED
        ) {
            Log.i(TAG, "Bluetooth permission not granted: cable only")
            return
        }
        val adapter = getSystemService(BluetoothManager::class.java)?.adapter
        if (adapter == null || !adapter.isEnabled) {
            Log.i(TAG, "Bluetooth off: cable only")
            return
        }
        val bt = try {
            adapter.listenUsingRfcommWithServiceRecord("Tethra", Proto.RFCOMM_UUID)
        } catch (e: IOException) {
            Log.w(TAG, "RFCOMM listen failed", e)
            return
        }
        btServer = bt
        acceptLoop("tethra-bt") {
            val socket = bt.accept()
            Triple(socket.inputStream, socket.outputStream, socket as Closeable)
        }.let { serve -> serve(ShareState.Transport.Bluetooth) }
    }

    /** Returns a starter that runs accept → session in a loop on its own thread. */
    private fun acceptLoop(
        name: String,
        accept: () -> Triple<InputStream, OutputStream, Closeable>,
    ): (ShareState.Transport) -> Unit = { transport ->
        acceptThreads += Thread({
            while (!stopping) {
                val (input, output, closeable) = try { accept() } catch (e: IOException) { break }
                runSession(transport, input, output, closeable)
            }
        }, name).apply { start() }
    }

    private fun runSession(transport: ShareState.Transport, input: InputStream, output: OutputStream, closeable: Closeable) {
        val settings = if (transport == ShareState.Transport.Bluetooth) bluetoothSettings else cableSettings
        val sess = Session(
            input, output, closeable, this, settings, deviceId(), deviceName(),
            object : Session.Events {
                override fun onStreaming(peerName: String, width: Int, height: Int) =
                    ShareState.set(ShareState.Streaming(peerName, transport, width, height))

                override fun onReport(latencyMs: Int, fps: Int, bitrate: Int) = ShareState.update {
                    if (it is ShareState.Streaming) it.copy(latencyMs = latencyMs, fps = fps, bitrateKbps = bitrate / 1000) else it
                }

                override fun isPaired(peerId: String) = PairedPcs.isPaired(this@ShareService, peerId)
                override fun onPairingCode(peerName: String, code: Int) =
                    ShareState.set(ShareState.Pairing(peerName, code, transport))
                override fun onPaired(peerId: String, peerName: String) =
                    PairedPcs.remember(this@ShareService, peerId, peerName)
            },
        )
        val replaced: Session?
        synchronized(sessionLock) {
            val current = session
            replaced = if (current != null && sessionTransport == ShareState.Transport.Bluetooth &&
                transport == ShareState.Transport.Cable
            ) current else null
            if (current != null && replaced == null) { // already streaming; first receiver wins
                try { closeable.close() } catch (_: IOException) {}
                return
            }
            // Cable plugged in while on Bluetooth: the faster link takes over.
            activeSettings = settings
            session = sess
            sessionTransport = transport
        }
        replaced?.close()
        var declined = false
        try {
            sess.run()
        } catch (e: Session.PairingDeclined) {
            declined = true
        } catch (e: Exception) {
            Log.i(TAG, "receiver disconnected ($transport): ${e.message}")
        } finally {
            val wasCurrent = synchronized(sessionLock) {
                (session === sess).also { if (it) session = null }
            }
            if (!wasCurrent && !declined) return // replaced by a cable session: it owns the state now
            if (declined) {
                // Stop for good: otherwise the PC reconnects and asks again every second.
                main.post { ShareState.set(ShareState.Declined); stopSelf() }
            } else if (!stopping) {
                ShareState.set(ShareState.Waiting)
            }
        }
    }

    // --- CaptureHost ---

    override fun geometry(): Geometry {
        val size = Point()
        @Suppress("DEPRECATION")
        defaultDisplay().getRealSize(size)
        val s = activeSettings
        val (w, h) = ScreenEncoder.pickSize(size.x, size.y, s.maxLongEdge, s.fps)
        return Geometry(w, h, defaultDisplay().rotation * 90)
    }

    /** Synchronous on purpose: the old encoder's surface must be detached before it is released. */
    @Synchronized
    override fun attach(encoder: ScreenEncoder?) {
        val vd = virtualDisplay ?: return
        if (encoder != null) {
            vd.resize(encoder.width, encoder.height, resources.displayMetrics.densityDpi)
            vd.surface = encoder.inputSurface
        } else {
            vd.surface = null
        }
    }

    private val displayListener = object : DisplayManager.DisplayListener {
        override fun onDisplayAdded(displayId: Int) {}
        override fun onDisplayRemoved(displayId: Int) {}
        override fun onDisplayChanged(displayId: Int) {
            if (displayId != Display.DEFAULT_DISPLAY) return
            val rotation = defaultDisplay().rotation
            if (rotation == lastRotation) return
            lastRotation = rotation
            // Restart the encoder off the main thread; the connection stays open.
            session?.let { s -> Thread({ s.restartEncoder() }, "tethra-rotate").start() }
        }
    }

    private fun defaultDisplay(): Display = displayManager.getDisplay(Display.DEFAULT_DISPLAY)

    private fun deviceName(): String =
        Settings.Global.getString(contentResolver, Settings.Global.DEVICE_NAME) ?: Build.MODEL

    private fun deviceId(): ByteArray {
        val prefs = getSharedPreferences("tethra", Context.MODE_PRIVATE)
        val id = prefs.getString("device_id", null) ?: UUID.randomUUID().toString().also {
            prefs.edit().putString("device_id", it).apply()
        }
        val u = UUID.fromString(id)
        return java.nio.ByteBuffer.allocate(16).putLong(u.mostSignificantBits).putLong(u.leastSignificantBits).array()
    }

    private fun buildNotification(): Notification {
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(
            NotificationChannel(CHANNEL_ID, getString(R.string.notif_channel), NotificationManager.IMPORTANCE_LOW)
        )
        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE,
        )
        val stop = PendingIntent.getService(
            this, 1, Intent(this, ShareService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE,
        )
        return Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_share)
            .setContentTitle(getString(R.string.notif_title))
            .setContentText(getString(R.string.notif_text))
            .setOngoing(true)
            .setContentIntent(open)
            .addAction(Notification.Action.Builder(null, getString(R.string.stop_sharing), stop).build())
            .build()
    }

    override fun onDestroy() {
        stopping = true
        try { server?.close() } catch (_: IOException) {}
        try { btServer?.close() } catch (_: IOException) {}
        if (btReceiverRegistered) unregisterReceiver(btStateReceiver)
        session?.close()
        acceptThreads.forEach { it.interrupt() }
        if (::displayManager.isInitialized) displayManager.unregisterDisplayListener(displayListener)
        virtualDisplay?.release()
        if (::projection.isInitialized) projection.stop()
        if (ShareState.state.value !is ShareState.Declined) ShareState.set(ShareState.Idle)
        super.onDestroy()
    }

    companion object {
        private const val TAG = "Tethra"
        private const val CHANNEL_ID = "sharing"
        private const val NOTIFICATION_ID = 1
        const val ACTION_STOP = "app.tethra.STOP"
        const val EXTRA_RESULT_CODE = "resultCode"
        const val EXTRA_DATA = "data"

        fun start(context: Context, resultCode: Int, data: Intent) {
            val i = Intent(context, ShareService::class.java)
                .putExtra(EXTRA_RESULT_CODE, resultCode)
                .putExtra(EXTRA_DATA, data)
            context.startForegroundService(i)
        }

        fun stop(context: Context) {
            context.startService(Intent(context, ShareService::class.java).setAction(ACTION_STOP))
        }
    }
}
