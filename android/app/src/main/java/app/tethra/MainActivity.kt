package app.tethra

import android.Manifest
import android.app.Activity
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionConfig
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.activity.compose.BackHandler
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue

class MainActivity : ComponentActivity() {

    private val projectionRequest = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) { r ->
        if (r.resultCode == Activity.RESULT_OK && r.data != null) ShareService.start(this, r.resultCode, r.data!!)
    }

    private val permissions = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { }

    override fun attachBaseContext(newBase: android.content.Context) = super.attachBaseContext(Prefs.wrap(newBase))

    /** Bluetooth on/off, for the "only the cable works" hint. */
    private val bluetoothOn = androidx.compose.runtime.mutableStateOf(true)
    private val btReceiver = object : android.content.BroadcastReceiver() {
        override fun onReceive(context: android.content.Context, intent: android.content.Intent) = refreshBluetooth()
    }

    private fun refreshBluetooth() {
        val adapter = getSystemService(android.bluetooth.BluetoothManager::class.java)?.adapter
        bluetoothOn.value = adapter?.isEnabled == true
    }

    override fun onResume() {
        super.onResume()
        refreshBluetooth()
    }

    override fun onDestroy() {
        unregisterReceiver(btReceiver)
        super.onDestroy()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        PairedPcs.load(this)
        // Notifications: the "you are sharing" notice with its Stop button.
        // Nearby devices (Bluetooth connect): only to accept the paired PC. Without it, cable still works.
        val wanted = buildList {
            if (Build.VERSION.SDK_INT >= 33) add(Manifest.permission.POST_NOTIFICATIONS)
            if (Build.VERSION.SDK_INT >= 31) add(Manifest.permission.BLUETOOTH_CONNECT)
        }.filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
        if (wanted.isNotEmpty()) permissions.launch(wanted.toTypedArray())
        registerReceiver(btReceiver, android.content.IntentFilter(android.bluetooth.BluetoothAdapter.ACTION_STATE_CHANGED))
        setContent {
            TethraTheme {
                val state by ShareState.state.collectAsState()
                var showSettings by rememberSaveable { mutableStateOf(false) }
                if (showSettings) {
                    BackHandler { showSettings = false }
                    SettingsScreen(
                        sharing = state.isSharing,
                        onBack = { showSettings = false },
                        onLanguage = { tag ->
                            Prefs.setLanguage(this, tag)
                            if (Build.VERSION.SDK_INT < 33) recreate() // 13+: the system recreates us
                        },
                    )
                } else {
                    val hint = when {
                        Prefs.connection(this) == Prefs.Connection.Cable -> null
                        !bluetoothOn.value -> stringResource(R.string.hint_bluetooth_off)
                        Build.VERSION.SDK_INT >= 31 &&
                            checkSelfPermission(Manifest.permission.BLUETOOTH_CONNECT) != PackageManager.PERMISSION_GRANTED ->
                            stringResource(R.string.hint_bluetooth_permission)
                        else -> null
                    }
                    MainScreen(
                        state, hint,
                        onStart = ::requestCapture,
                        onStop = { ShareService.stop(this) },
                        onSettings = { showSettings = true },
                    )
                }
            }
        }
    }

    private fun requestCapture() {
        val mpm = getSystemService(MediaProjectionManager::class.java)
        val intent = if (Build.VERSION.SDK_INT >= 34) {
            // Whole screen only: a single-app share would show black when switching apps.
            mpm.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())
        } else {
            mpm.createScreenCaptureIntent()
        }
        projectionRequest.launch(intent)
    }
}

@Composable
private fun TethraTheme(content: @Composable () -> Unit) {
    val dark = isSystemInDarkTheme()
    val ctx = LocalContext.current
    val colors = when {
        Build.VERSION.SDK_INT >= 31 -> if (dark) dynamicDarkColorScheme(ctx) else dynamicLightColorScheme(ctx)
        dark -> darkColorScheme()
        else -> lightColorScheme()
    }
    MaterialTheme(colorScheme = colors, content = content)
}

@Composable
private fun MainScreen(state: ShareState, hint: String?, onStart: () -> Unit, onStop: () -> Unit, onSettings: () -> Unit) {
    Surface(Modifier.fillMaxSize()) {
        Box(Modifier.fillMaxSize().safeDrawingPadding()) {
            IconButton(onClick = onSettings, modifier = Modifier.align(Alignment.TopEnd).padding(8.dp)) {
                Icon(Icons.Filled.Settings, contentDescription = stringResource(R.string.settings))
            }
        }
        Box(
            Modifier.fillMaxSize().safeDrawingPadding().verticalScroll(rememberScrollState()),
            contentAlignment = Alignment.Center,
        ) {
            Column(
                Modifier.widthIn(max = 480.dp).fillMaxWidth().padding(24.dp),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(16.dp),
            ) {
                Text(stringResource(R.string.app_name), style = MaterialTheme.typography.headlineMedium)
                StatusCard(state)
                if (hint != null && !(state is ShareState.Streaming || state is ShareState.Pairing)) {
                    Text(
                        hint, style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center,
                    )
                }
                Spacer(Modifier.height(8.dp))

                val sharing = state.isSharing
                Button(
                    onClick = if (sharing) onStop else onStart,
                    modifier = Modifier.fillMaxWidth().height(72.dp),
                    colors = if (sharing) ButtonDefaults.buttonColors(
                        containerColor = MaterialTheme.colorScheme.error,
                        contentColor = MaterialTheme.colorScheme.onError,
                    ) else ButtonDefaults.buttonColors(),
                ) {
                    Text(
                        stringResource(if (sharing) R.string.stop_sharing else R.string.start_sharing),
                        style = MaterialTheme.typography.titleLarge,
                    )
                }
            }
        }
    }
}

@Composable
private fun StatusCard(state: ShareState) {
    Card(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(20.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            val (title, body) = when (state) {
                ShareState.Idle -> stringResource(R.string.status_idle) to stringResource(R.string.status_idle_body)
                ShareState.Waiting -> stringResource(R.string.status_waiting) to stringResource(R.string.status_waiting_body)
                is ShareState.Streaming -> {
                    val transport = stringResource(
                        if (state.transport == ShareState.Transport.Cable) R.string.transport_cable else R.string.transport_bluetooth
                    )
                    val details = buildString {
                        append(transport).append(" · ").append(state.width).append('×').append(state.height)
                        state.fps?.let { append(" · ").append(it).append(" fps") }
                        state.latencyMs?.let { append(" · ").append(it).append(" ms") }
                        state.bitrateKbps?.let { append(" · ").append(it).append(" kbps") }
                    }
                    stringResource(R.string.status_streaming, state.peerName) to details
                }
                is ShareState.Failed -> stringResource(R.string.status_failed) to state.reason
                is ShareState.Pairing -> stringResource(R.string.status_pairing, state.peerName) to
                    stringResource(R.string.status_pairing_body)
                ShareState.Declined -> stringResource(R.string.status_declined) to stringResource(R.string.status_declined_body)
            }
            Text(title, style = MaterialTheme.typography.titleMedium)
            if (state is ShareState.Pairing) {
                // Same digits as on the PC. Grouped 3+3 so they are easy to compare.
                val code = "%06d".format(java.util.Locale.ROOT, state.code)
                Text(
                    code.substring(0, 3) + " " + code.substring(3),
                    style = MaterialTheme.typography.displayMedium,
                    color = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.fillMaxWidth(),
                    textAlign = TextAlign.Center,
                )
            }
            Text(body, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}
