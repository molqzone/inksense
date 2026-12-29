package io.inksense.app

import android.app.Application
import android.content.pm.ActivityInfo
import android.content.pm.ApplicationInfo
import android.os.Bundle
import android.view.KeyEvent
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.lifecycleScope
import dagger.hilt.android.AndroidEntryPoint
import dagger.hilt.android.HiltAndroidApp
import io.inksense.design.Studio
import io.inksense.protocol.pairedToken
import kotlinx.collections.immutable.persistentListOf
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import timber.log.Timber
import java.security.SecureRandom
import javax.inject.Inject

@HiltAndroidApp
class InkSense : Application() {
    override fun onCreate() {
        super.onCreate()
        if (applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE != 0) Timber.plant(Timber.DebugTree())
    }
}

@AndroidEntryPoint
class MainActivity : ComponentActivity() {
    @Inject lateinit var prefs: PreferencesStore

    @Inject lateinit var discovery: Discovery

    private var connection by mutableStateOf<Session?>(null)
    private var pairing by mutableStateOf<Host?>(null)
    private var issue by mutableStateOf<String?>(null)
    private var pauseUsb by mutableStateOf(false)
    private var silent = false
    private var leaving = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            val options by prefs.options.collectAsStateWithLifecycle(null)
            options?.let { settings ->
                Studio(settings.palette, settings.contrast) { Screen(settings) }
            }
        }
    }

    @Composable
    private fun Screen(settings: Options) {
        val current = connection
        val stream = current?.stream?.collectAsState()?.value
        val update: (Options) -> Unit = { lifecycleScope.launch { prefs.save(it) } }
        if (current != null && stream != null) {
            DisposableEffect(current) {
                val insets = WindowCompat.getInsetsController(window, window.decorView)
                insets.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
                insets.hide(WindowInsetsCompat.Type.systemBars())
                onDispose {
                    insets.show(WindowInsetsCompat.Type.systemBars())
                    requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_USER_LANDSCAPE
                }
            }
            LaunchedEffect(stream.extended, stream.width, stream.height) {
                requestedOrientation = if (stream.extended && stream.height > stream.width) {
                    ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
                } else {
                    ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE
                }
            }
            Workbench(current, stream, settings, update) {
                pauseUsb = true
                leaving = true
                current.disconnect()
            }
        } else {
            val hosts by remember { discovery.hosts() }.collectAsStateWithLifecycle(persistentListOf())
            LaunchedEffect(settings.autoUsb, pauseUsb) {
                while (settings.autoUsb && !pauseUsb) {
                    if (lifecycle.currentState.isAtLeast(Lifecycle.State.RESUMED) && pairing == null && connection == null) {
                        connect(Host.USB, automatic = true)
                    }
                    delay(2000)
                }
            }
            Lobby(
                hosts,
                settings,
                update,
                if (silent) null else current?.host,
                issue,
                pairing,
                { host ->
                    if (silent && current != null) {
                        connection = null
                        current.close()
                    }
                    connect(host)
                },
                { code ->
                    val host = pairing
                    pairing = null
                    if (host != null && code != null) connect(host, code)
                },
            )
        }
    }

    @Suppress("DEPRECATION")
    private fun connect(host: Host, code: String? = null, automatic: Boolean = false) {
        if (connection != null) return
        val session = Session(host)
        silent = automatic
        leaving = false
        connection = session
        if (!automatic) issue = null
        lifecycleScope.launch {
            try {
                val token = when {
                    host.usb -> 0L
                    code != null -> (SecureRandom().nextLong() and -1048576L) or code.toLong()
                    else -> prefs.token(host) ?: run {
                        pairing = host
                        return@launch
                    }
                }
                val metrics = resources.displayMetrics
                val rate = windowManager.defaultDisplay.refreshRate.toInt()
                session.run(metrics.widthPixels, metrics.heightPixels, rate, token) { id ->
                    if (!host.usb) prefs.remember(host, if (code != null) pairedToken(token, id) else token)
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (failure: Rejected) {
                if (connection !== session || leaving) return@launch
                if (!host.usb && failure.status in 1..2) {
                    prefs.forget(host)
                    pairing = host
                }
                issue = failure.message
            } catch (failure: java.io.IOException) {
                reportFailure(session, automatic, failure)
            } catch (failure: IllegalArgumentException) {
                reportFailure(session, automatic, failure)
            } catch (failure: IllegalStateException) {
                reportFailure(session, automatic, failure)
            } finally {
                session.close()
                if (connection === session) connection = null
            }
        }
    }

    private fun reportFailure(session: Session, automatic: Boolean, failure: Exception) {
        if (connection !== session || leaving || automatic && session.stream.value == null) return
        issue = "连接已中断，请检查电脑端和网络"
        Timber.i(failure, "Session ended")
    }

    override fun onStop() {
        leaving = true
        connection?.let { if (it.stream.value != null) it.disconnect() else it.close() }
        super.onStop()
    }

    override fun onKeyUp(keyCode: Int, event: KeyEvent): Boolean {
        val current = connection
        if (keyCode == KeyEvent.KEYCODE_STYLUS_BUTTON_TAIL && current?.stream?.value != null) {
            current.key(15, 3)
            return true
        }
        return super.onKeyUp(keyCode, event)
    }
}
