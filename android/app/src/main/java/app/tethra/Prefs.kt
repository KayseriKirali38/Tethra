package app.tethra

import android.app.LocaleManager
import android.content.Context
import android.content.res.Configuration
import android.os.Build
import android.os.LocaleList
import java.util.Locale

/** User choices. Stored locally; read when sharing starts. */
object Prefs {
    enum class Quality { Auto, Smooth, Sharp }
    enum class Connection { Auto, Cable, Bluetooth }

    private const val FILE = "tethra"

    private fun prefs(c: Context) = c.getSharedPreferences(FILE, Context.MODE_PRIVATE)

    // Enum names are stored as written in code (ASCII), never lower/upper-cased: no i/İ surprises.
    fun quality(c: Context): Quality =
        runCatching { Quality.valueOf(prefs(c).getString("quality", null)!!) }.getOrDefault(Quality.Auto)

    fun setQuality(c: Context, q: Quality) = prefs(c).edit().putString("quality", q.name).apply()

    fun connection(c: Context): Connection =
        runCatching { Connection.valueOf(prefs(c).getString("connection", null)!!) }.getOrDefault(Connection.Auto)

    fun setConnection(c: Context, v: Connection) = prefs(c).edit().putString("connection", v.name).apply()

    // ---- Language: "" = follow the phone, else "en" / "tr" ----

    fun language(c: Context): String =
        if (Build.VERSION.SDK_INT >= 33) {
            c.getSystemService(LocaleManager::class.java).applicationLocales.get(0)?.language ?: ""
        } else {
            prefs(c).getString("language", "") ?: ""
        }

    /** Android 13+: the system stores it (also shown in the phone's per-app language settings). */
    fun setLanguage(c: Context, tag: String) {
        if (Build.VERSION.SDK_INT >= 33) {
            c.getSystemService(LocaleManager::class.java).applicationLocales =
                if (tag.isEmpty()) LocaleList.getEmptyLocaleList() else LocaleList.forLanguageTags(tag)
        } else {
            prefs(c).edit().putString("language", tag).apply()
        }
    }

    /** Android 8–12 only: wrap a base context so resources use the chosen language. */
    fun wrap(base: Context): Context {
        if (Build.VERSION.SDK_INT >= 33) return base
        val tag = base.getSharedPreferences(FILE, Context.MODE_PRIVATE).getString("language", "") ?: ""
        if (tag.isEmpty()) return base
        val locale = Locale.forLanguageTag(tag)
        Locale.setDefault(locale)
        val config = Configuration(base.resources.configuration).apply { setLocale(locale) }
        return base.createConfigurationContext(config)
    }
}
