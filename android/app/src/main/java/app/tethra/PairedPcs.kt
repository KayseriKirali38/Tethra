package app.tethra

import android.content.Context
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow

/** PCs the user accepted a pairing code with. Stored locally only; keys are hex device ids. */
object PairedPcs {
    data class Pc(val id: String, val name: String, val lastSeenMs: Long)

    private const val PREFS = "paired_pcs"
    private val _list = MutableStateFlow<List<Pc>>(emptyList())
    val list: StateFlow<List<Pc>> = _list

    fun load(context: Context) {
        val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        _list.value = prefs.all.mapNotNull { (id, v) ->
            val parts = (v as? String)?.split('\t', limit = 2) ?: return@mapNotNull null
            Pc(id, parts.getOrElse(1) { "" }, parts[0].toLongOrNull() ?: 0)
        }.sortedByDescending { it.lastSeenMs }
    }

    fun isPaired(context: Context, id: String): Boolean =
        context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).contains(id)

    fun remember(context: Context, id: String, name: String) {
        context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit()
            .putString(id, "${System.currentTimeMillis()}\t$name").apply()
        load(context)
    }

    fun forget(context: Context, id: String) {
        context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).edit().remove(id).apply()
        load(context)
    }
}
