package io.inksense.app

import android.content.Context
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.intPreferencesKey
import androidx.datastore.preferences.core.longPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import dagger.hilt.android.qualifiers.ApplicationContext
import io.inksense.design.Palette
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import javax.inject.Inject

private val Context.store by preferencesDataStore("studio")

data class Options(
    val autoUsb: Boolean = true,
    val cursor: Boolean = true,
    val predict: Boolean = false,
    val right: Boolean = false,
    val palette: Palette = Palette.Obsidian,
    val contrast: Int = 0,
    val reduceMotion: Boolean = false,
    val last: String? = null,
)

class PreferencesStore
@Inject
constructor(
    @ApplicationContext context: Context,
) {
    private val store = context.store
    private val usb = booleanPreferencesKey("usb")
    private val cursor = booleanPreferencesKey("cursor")
    private val predict = booleanPreferencesKey("predict")
    private val right = booleanPreferencesKey("right")
    private val palette = intPreferencesKey("palette")
    private val contrast = intPreferencesKey("contrast")
    private val reduce = booleanPreferencesKey("reduce")
    private val last = stringPreferencesKey("last")

    val options =
        store.data.map { prefs ->
            Options(
                prefs[usb] ?: true,
                prefs[cursor] ?: true,
                prefs[predict] ?: false,
                prefs[right] ?: false,
                Palette.entries.getOrElse(prefs[palette] ?: 0) { Palette.Obsidian },
                prefs[contrast] ?: 0,
                prefs[reduce] ?: false,
                prefs[last],
            )
        }

    suspend fun save(value: Options) {
        store.edit {
            it[usb] = value.autoUsb
            it[cursor] = value.cursor
            it[predict] = value.predict
            it[right] = value.right
            it[palette] = value.palette.ordinal
            it[contrast] = value.contrast
            it[reduce] = value.reduceMotion
        }
    }

    private fun key(host: Host): Preferences.Key<Long> = longPreferencesKey("paired.${host.name}.${host.address}")

    suspend fun token(host: Host) = store.data.first()[key(host)]

    suspend fun forget(host: Host) {
        store.edit { it.remove(key(host)) }
    }

    suspend fun remember(
        host: Host,
        token: Long,
    ) {
        store.edit {
            it[last] = host.address
            it[key(host)] = token
        }
    }
}
