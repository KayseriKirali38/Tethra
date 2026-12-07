package app.tethra

import android.text.format.DateUtils
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.unit.dp

@Composable
fun SettingsScreen(sharing: Boolean, onBack: () -> Unit, onLanguage: (String) -> Unit) {
    val ctx = LocalContext.current
    Surface(Modifier.fillMaxSize()) {
        Box(
            Modifier.fillMaxSize().safeDrawingPadding().verticalScroll(rememberScrollState()),
            contentAlignment = Alignment.TopCenter,
        ) {
            Column(Modifier.widthIn(max = 560.dp).fillMaxWidth().padding(bottom = 24.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(4.dp)) {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = stringResource(R.string.back))
                    }
                    Text(stringResource(R.string.settings), style = MaterialTheme.typography.titleLarge)
                }

                if (sharing) {
                    Text(
                        stringResource(R.string.settings_next_time),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.padding(horizontal = 24.dp, vertical = 4.dp),
                    )
                }

                Section(R.string.settings_language)
                var language by remember { mutableStateOf(Prefs.language(ctx)) }
                // Language names are written in their own language and are not translated.
                Choices(
                    listOf("" to stringResource(R.string.language_system), "en" to "English", "tr" to "Türkçe"),
                    language,
                ) { language = it; onLanguage(it) }

                Section(R.string.settings_quality)
                var quality by remember { mutableStateOf(Prefs.quality(ctx)) }
                Choices(
                    listOf(
                        Prefs.Quality.Auto to stringResource(R.string.quality_auto),
                        Prefs.Quality.Smooth to stringResource(R.string.quality_smooth),
                        Prefs.Quality.Sharp to stringResource(R.string.quality_sharp),
                    ),
                    quality,
                ) { quality = it; Prefs.setQuality(ctx, it) }

                Section(R.string.settings_connection)
                var connection by remember { mutableStateOf(Prefs.connection(ctx)) }
                Choices(
                    listOf(
                        Prefs.Connection.Auto to stringResource(R.string.connection_auto),
                        Prefs.Connection.Cable to stringResource(R.string.connection_cable),
                        Prefs.Connection.Bluetooth to stringResource(R.string.connection_bluetooth),
                    ),
                    connection,
                ) { connection = it; Prefs.setConnection(ctx, it) }

                Section(R.string.settings_paired)
                val paired by PairedPcs.list.collectAsState()
                if (paired.isEmpty()) {
                    Text(
                        stringResource(R.string.paired_empty),
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.padding(horizontal = 24.dp, vertical = 8.dp),
                    )
                }
                paired.forEach { pc ->
                    Row(
                        Modifier.fillMaxWidth().padding(start = 24.dp, end = 12.dp, top = 4.dp, bottom = 4.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Column(Modifier.weight(1f)) {
                            Text(pc.name, style = MaterialTheme.typography.bodyLarge)
                            Text(
                                stringResource(
                                    R.string.last_seen,
                                    DateUtils.getRelativeTimeSpanString(pc.lastSeenMs).toString(),
                                ),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                            )
                        }
                        TextButton(onClick = { PairedPcs.forget(ctx, pc.id) }) { Text(stringResource(R.string.forget)) }
                    }
                }
            }
        }
    }
}

@Composable
private fun Section(title: Int) {
    HorizontalDivider(Modifier.padding(top = 16.dp))
    Text(
        stringResource(title),
        style = MaterialTheme.typography.titleSmall,
        color = MaterialTheme.colorScheme.primary,
        modifier = Modifier.padding(start = 24.dp, end = 24.dp, top = 16.dp, bottom = 4.dp),
    )
}

@Composable
private fun <T> Choices(options: List<Pair<T, String>>, selected: T, onSelect: (T) -> Unit) {
    Column(Modifier.selectableGroup(), verticalArrangement = Arrangement.spacedBy(0.dp)) {
        options.forEach { (value, label) ->
            Row(
                Modifier.fillMaxWidth()
                    .selectable(selected = value == selected, role = Role.RadioButton) { onSelect(value) }
                    .padding(horizontal = 12.dp, vertical = 2.dp),
                verticalAlignment = Alignment.CenterVertically,
            ) {
                RadioButton(selected = value == selected, onClick = null, modifier = Modifier.padding(12.dp))
                Text(label, style = MaterialTheme.typography.bodyLarge)
            }
        }
    }
}
