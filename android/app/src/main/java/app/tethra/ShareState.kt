package app.tethra

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow

/** App-wide sharing state, written by [ShareService], read by the UI. */
sealed interface ShareState {
    data object Idle : ShareState
    /** Capturing permission granted, waiting for the PC to connect. */
    data object Waiting : ShareState
    /** A new PC connected: show [code] until it is accepted on the PC. */
    data class Pairing(val peerName: String, val code: Int, val transport: Transport) : ShareState
    /** The PC declined the pairing code; sharing stopped. */
    data object Declined : ShareState
    data class Streaming(
        val peerName: String,
        val transport: Transport,
        val width: Int,
        val height: Int,
        val latencyMs: Int? = null,
        val fps: Int? = null,
        val bitrateKbps: Int? = null,
    ) : ShareState
    data class Failed(val reason: String) : ShareState

    enum class Transport { Cable, Bluetooth }

    /** The capture is running (waiting, pairing or streaming): show Stop. */
    val isSharing: Boolean get() = this is Waiting || this is Pairing || this is Streaming

    companion object {
        private val _state = MutableStateFlow<ShareState>(Idle)
        val state: StateFlow<ShareState> = _state
        internal fun set(s: ShareState) { _state.value = s }
        internal fun update(f: (ShareState) -> ShareState) { _state.value = f(_state.value) }
    }
}
