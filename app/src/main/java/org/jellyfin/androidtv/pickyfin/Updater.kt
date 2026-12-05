package org.jellyfin.androidtv.pickyfin

import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.content.ContextWrapper
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.provider.Settings
import android.util.TypedValue
import android.view.View
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import androidx.core.content.FileProvider
import androidx.lifecycle.DefaultLifecycleObserver
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.ProcessLifecycleOwner
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import okhttp3.OkHttpClient
import okhttp3.Request
import org.jellyfin.androidtv.BuildConfig
import org.jellyfin.androidtv.R
import timber.log.Timber
import java.io.File
import java.security.MessageDigest
import java.util.concurrent.TimeUnit

/**
 * Checks GitHub Releases for a newer build of this app and installs it in the
 * foreground: a dialog shows the download progress, can cancel it, shows what
 * went wrong and offers a retry.
 *
 * A sideloaded app can't update itself silently on Fire TV or Android TV: the
 * system installer always asks the user to confirm. So after the download the
 * APK is checked (size, checksum, same package, newer version, same signature)
 * and handed to the installer, which shows its own one-click prompt.
 *
 * The repository may hold releases of several Pickyfin apps, so only releases
 * tagged tv-v<version> count.
 *
 * It checks every time the app is opened, including when it comes back from the
 * background (Fire TV keeps apps in memory, so that's the usual way it opens), but
 * only once per opening: coming back from the player doesn't ask again. Settings
 * has a "Check for updates" button that checks right away.
 *
 * "Remind me later" waits 7 days before asking about any update again on its own;
 * "Skip this version" never asks about that release again on its own. A manual
 * check ignores both.
 *
 * Builds without a configured repository (local builds) never check.
 */
object Updater {
	private const val PREFERENCES = "pickyfin_updater"
	private const val KEY_SKIPPED_TAG = "skipped_tag"
	private const val KEY_REMIND_AFTER = "remind_after"
	private const val REMIND_LATER_MS = 7L * 24 * 60 * 60 * 1000
	private const val TAG_PREFIX = "tv-v"
	private const val MAX_APK_SIZE = 300_000_000L

	private val json = Json { ignoreUnknownKeys = true }

	// Outlives a single screen, so a download keeps going while the user moves around
	private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

	// A client of its own: update checks go to GitHub and must never carry the
	// server's access header.
	private val http by lazy {
		OkHttpClient.Builder()
			.connectTimeout(15, TimeUnit.SECONDS)
			.readTimeout(30, TimeUnit.SECONDS)
			.callTimeout(10, TimeUnit.MINUTES)
			.build()
	}

	@Serializable
	private data class Release(
		@SerialName("tag_name") val tagName: String,
		val draft: Boolean = false,
		val prerelease: Boolean = false,
		val assets: List<Asset> = emptyList(),
	)

	@Serializable
	private data class Asset(
		val name: String,
		val size: Long = 0,
		val digest: String? = null,
		@SerialName("browser_download_url") val downloadUrl: String,
	)

	/** A release newer than the installed app. */
	private data class Update(val tag: String, val version: String, val apk: Asset)

	/** What the settings screen shows under "Check for updates". */
	sealed interface Status {
		data object Idle : Status
		data object Checking : Status
		data object UpToDate : Status
		data class Available(val version: String) : Status
		data class Failed(val message: String) : Status
	}

	private val _status = MutableStateFlow<Status>(Status.Idle)
	val status: StateFlow<Status> = _status.asStateFlow()

	/** Whether this build can update itself at all. */
	val enabled: Boolean get() = BuildConfig.PICKYFIN_UPDATE_REPOSITORY.isNotBlank()

	// Whether this opening of the app was already checked; reset when the whole app
	// goes to the background
	private var checkedThisOpening = false
	private var watchingAppLifecycle = false

	private var checkJob: Job? = null
	private var downloadJob: Job? = null
	private var update: Update? = null
	private var installer: File? = null
	private var waitingForInstallPermission = false
	private var dialog: UpdateDialog? = null

	/** Call when the main screen resumes; checks once per opening of the app. */
	fun checkOnOpen(activity: Activity) {
		if (!enabled) return

		if (!watchingAppLifecycle) {
			watchingAppLifecycle = true
			ProcessLifecycleOwner.get().lifecycle.addObserver(object : DefaultLifecycleObserver {
				override fun onStop(owner: LifecycleOwner) {
					checkedThisOpening = false
				}
			})
		}

		// Back from the "install unknown apps" screen: carry on where we stopped
		if (waitingForInstallPermission) {
			waitingForInstallPermission = false
			checkedThisOpening = true
			if (canInstall(activity)) install(activity)
			else showDialog(activity).showError(activity.getString(R.string.pickyfin_update_allow_denied))
			return
		}

		if (checkedThisOpening || dialog != null) return
		checkedThisOpening = true

		val preferences = preferences(activity)
		if (System.currentTimeMillis() < preferences.getLong(KEY_REMIND_AFTER, 0)) return

		check(activity, manual = false)
	}

	/** "Check for updates" in settings: checks now and always says what it found. */
	fun checkNow(context: Context) {
		val activity = context.findActivity() ?: return
		if (!enabled) return
		if (downloadJob?.isActive == true || installer != null) {
			showDialog(activity)
			return
		}
		check(activity, manual = true)
	}

	private fun check(activity: Activity, manual: Boolean) {
		if (checkJob?.isActive == true || downloadJob?.isActive == true) return
		_status.value = Status.Checking

		checkJob = scope.launch {
			val result = withContext(Dispatchers.IO) { runCatching { findUpdate(BuildConfig.PICKYFIN_UPDATE_REPOSITORY) } }
			val found = result.getOrElse { error ->
				if (error is CancellationException) throw error
				Timber.w(error, "Pickyfin: update check failed")
				_status.value = Status.Failed(activity.getString(R.string.pickyfin_update_check_failed))
				// Not reachable (e.g. network not up yet after waking): try again next time
				if (!manual) checkedThisOpening = false
				return@launch
			}

			if (found == null) {
				_status.value = Status.UpToDate
				return@launch
			}

			_status.value = Status.Available(found.version)
			if (!manual && preferences(activity).getString(KEY_SKIPPED_TAG, null) == found.tag) return@launch
			if (activity.isFinishing || activity.isDestroyed) return@launch

			if (update?.tag != found.tag) installer = null
			update = found
			showDialog(activity)
		}
	}

	private fun findUpdate(repository: String): Update? {
		val request = Request.Builder()
			.url("https://api.github.com/repos/$repository/releases?per_page=50")
			.header("Accept", "application/vnd.github+json")
			.header("User-Agent", "Pickyfin-TV/${BuildConfig.VERSION_NAME}")
			.build()
		val releases = http.newCall(request).execute().use { response ->
			check(response.isSuccessful) { "HTTP ${response.code}" }
			json.decodeFromString<List<Release>>(response.body?.string() ?: error("Empty response"))
		}

		val release = releases
			.filter { !it.draft && !it.prerelease && it.tagName.startsWith(TAG_PREFIX) }
			.maxByOrNull { versionCodeOf(it.tagName.removePrefix(TAG_PREFIX)) }
			?: return null
		val version = release.tagName.removePrefix(TAG_PREFIX)
		if (versionCodeOf(version) <= BuildConfig.VERSION_CODE) return null
		val apk = release.assets.firstOrNull { it.name.endsWith(".apk") } ?: return null
		return Update(release.tagName, version, apk)
	}

	private fun startDownload(activity: Activity) {
		val update = update ?: return
		if (downloadJob?.isActive == true) return
		if (installer != null) {
			install(activity)
			return
		}

		dialog?.showProgress(0)
		downloadJob = scope.launch {
			try {
				val file = download(activity.applicationContext, update) { progress -> dialog?.showProgress(progress) }
				installer = file
				val current = dialog?.activity ?: activity
				if (!current.isFinishing && !current.isDestroyed) install(current)
			} catch (cancelled: CancellationException) {
				throw cancelled
			} catch (error: Exception) {
				Timber.w(error, "Pickyfin: update download failed")
				dialog?.showError(error.message ?: activity.getString(R.string.pickyfin_update_failed))
			}
		}
	}

	private suspend fun download(context: Context, update: Update, onProgress: (Int) -> Unit): File = withContext(Dispatchers.IO) {
		val repository = BuildConfig.PICKYFIN_UPDATE_REPOSITORY
		val apk = update.apk
		check(apk.downloadUrl.startsWith("https://github.com/$repository/releases/download/")) {
			context.getString(R.string.pickyfin_update_error_address)
		}
		check(apk.size in 1..MAX_APK_SIZE) { context.getString(R.string.pickyfin_update_error_size) }

		val directory = File(context.cacheDir, "updates").apply {
			deleteRecursively()
			mkdirs()
		}
		val partial = File(directory, "update.part")
		val target = File(directory, "update.apk")
		try {
			val digest = MessageDigest.getInstance("SHA-256")
			http.newCall(Request.Builder().url(apk.downloadUrl).build()).execute().use { response ->
				check(response.isSuccessful) { context.getString(R.string.pickyfin_update_error_http, response.code) }
				val body = response.body ?: error(context.getString(R.string.pickyfin_update_error_incomplete))
				var received = 0L
				var lastProgress = -1
				body.byteStream().use { input ->
					partial.outputStream().use { output ->
						val buffer = ByteArray(64 * 1024)
						while (true) {
							currentCoroutineContext().ensureActive()
							val count = input.read(buffer)
							if (count < 0) break
							received += count
							check(received <= apk.size) { context.getString(R.string.pickyfin_update_error_size) }
							output.write(buffer, 0, count)
							digest.update(buffer, 0, count)
							val progress = (received * 100 / apk.size).toInt()
							if (progress != lastProgress) {
								lastProgress = progress
								withContext(Dispatchers.Main) { onProgress(progress) }
							}
						}
					}
				}
				check(received == apk.size) { context.getString(R.string.pickyfin_update_error_incomplete) }
			}

			val expected = apk.digest?.takeIf { it.matches(Regex("sha256:[0-9a-fA-F]{64}")) }?.removePrefix("sha256:")
			val actual = digest.digest().joinToString("") { "%02x".format(it) }
			check(expected == null || actual.equals(expected, ignoreCase = true)) {
				context.getString(R.string.pickyfin_update_error_checksum)
			}
			verifyPackage(context, partial)
			check(partial.renameTo(target)) { context.getString(R.string.pickyfin_update_failed) }
			target
		} finally {
			partial.delete()
		}
	}

	/** The APK must be this app, newer than what's installed and signed with the same key. */
	@Suppress("DEPRECATION")
	private fun verifyPackage(context: Context, file: File) {
		val pm = context.packageManager
		val flags = if (Build.VERSION.SDK_INT >= 28) PackageManager.GET_SIGNING_CERTIFICATES else PackageManager.GET_SIGNATURES
		val archive = pm.getPackageArchiveInfo(file.absolutePath, flags)
			?: error(context.getString(R.string.pickyfin_update_error_invalid))
		val installed = pm.getPackageInfo(context.packageName, flags)
		check(archive.packageName == context.packageName) { context.getString(R.string.pickyfin_update_error_invalid) }
		val versionCode = if (Build.VERSION.SDK_INT >= 28) archive.longVersionCode else archive.versionCode.toLong()
		check(versionCode > BuildConfig.VERSION_CODE) { context.getString(R.string.pickyfin_update_error_not_newer) }

		val downloaded = if (Build.VERSION.SDK_INT >= 28) archive.signingInfo?.apkContentsSigners else archive.signatures
		val current = if (Build.VERSION.SDK_INT >= 28) installed.signingInfo?.apkContentsSigners else installed.signatures
		check(!downloaded.isNullOrEmpty() && !current.isNullOrEmpty() && downloaded.toSet() == current.toSet()) {
			context.getString(R.string.pickyfin_update_error_signature)
		}
	}

	private fun canInstall(activity: Activity) =
		Build.VERSION.SDK_INT < Build.VERSION_CODES.O || activity.packageManager.canRequestPackageInstalls()

	private fun install(activity: Activity) {
		val file = installer?.takeIf { it.exists() } ?: run {
			installer = null
			showDialog(activity).showError(activity.getString(R.string.pickyfin_update_failed))
			return
		}

		// Android 8+ asks once per app whether it may install updates
		if (!canInstall(activity)) {
			waitingForInstallPermission = true
			showDialog(activity).showError(activity.getString(R.string.pickyfin_update_allow))
			try {
				activity.startActivity(
					Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${activity.packageName}"))
				)
			} catch (error: Exception) {
				Timber.w(error, "Pickyfin: could not open the install permission screen")
				waitingForInstallPermission = false
			}
			return
		}

		val uri = FileProvider.getUriForFile(activity, "${activity.packageName}.pickyfin.updates", file)
		@Suppress("DEPRECATION")
		val intent = Intent(Intent.ACTION_INSTALL_PACKAGE)
			.setDataAndType(uri, "application/vnd.android.package-archive")
			.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
		try {
			showDialog(activity).showReady()
			activity.startActivity(intent)
		} catch (error: Exception) {
			Timber.w(error, "Pickyfin: no installer available")
			showDialog(activity).showError(activity.getString(R.string.pickyfin_update_no_installer))
		}
	}

	private fun dismiss() {
		downloadJob?.cancel()
		downloadJob = null
		waitingForInstallPermission = false
		dialog?.close()
		dialog = null
	}

	/** Shows the update dialog on this activity, reusing it if it's already there. */
	private fun showDialog(activity: Activity): UpdateDialog {
		dialog?.takeIf { it.activity === activity && it.isShowing }?.let { return it }
		dialog?.close()
		return UpdateDialog(activity).also {
			dialog = it
			it.open()
			// The screen went away: close the dialog with it (a download keeps going and
			// shows up again from "Check for updates")
			(activity as? LifecycleOwner)?.lifecycle?.addObserver(object : DefaultLifecycleObserver {
				override fun onDestroy(owner: LifecycleOwner) {
					if (dialog === it) dialog = null
					it.close()
				}
			})
		}
	}

	private fun preferences(context: Context) = context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)

	private tailrec fun Context.findActivity(): Activity? = when (this) {
		is Activity -> this
		is ContextWrapper -> baseContext.findActivity()
		else -> null
	}

	/**
	 * The update dialog. Buttons don't close it by themselves, so it can switch
	 * between offering the update, showing the download and showing an error.
	 */
	private class UpdateDialog(val activity: Activity) {
		private val update = Updater.update
		private val padding = (24 * activity.resources.displayMetrics.density).toInt()

		private val message = TextView(activity).apply {
			setTextSize(TypedValue.COMPLEX_UNIT_SP, 16f)
		}
		private val progressBar = ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
			max = 100
			visibility = View.GONE
		}
		private val hint = TextView(activity).apply {
			setTextSize(TypedValue.COMPLEX_UNIT_SP, 13f)
			alpha = 0.7f
		}
		private val error = TextView(activity).apply {
			setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
			setTextColor(Color.rgb(0xFF, 0x8A, 0x80))
			visibility = View.GONE
		}

		private val alert: AlertDialog = AlertDialog.Builder(activity)
			.setTitle(activity.getString(R.string.pickyfin_update_title, update?.version.orEmpty()))
			.setView(LinearLayout(activity).apply {
				orientation = LinearLayout.VERTICAL
				setPadding(padding, padding / 2, padding, 0)
				addView(message)
				addView(progressBar, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
					topMargin = padding / 2
				})
				addView(hint, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
					topMargin = padding / 2
				})
				addView(error, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
					topMargin = padding / 2
				})
			})
			// Listeners are set once shown, so a click doesn't close the dialog
			.setPositiveButton(R.string.pickyfin_update_now, null)
			.setNegativeButton(R.string.pickyfin_update_later, null)
			.setNeutralButton(R.string.pickyfin_update_skip, null)
			.setOnCancelListener { Updater.dismiss() }
			.create()

		val isShowing get() = alert.isShowing

		fun open() {
			alert.setOnShowListener {
				positive().setOnClickListener { startDownload(activity) }
				negative().setOnClickListener {
					if (downloadJob?.isActive != true) {
						preferences(activity).edit().putLong(KEY_REMIND_AFTER, System.currentTimeMillis() + REMIND_LATER_MS).apply()
					}
					Updater.dismiss()
				}
				neutral().setOnClickListener {
					update?.let { preferences(activity).edit().putString(KEY_SKIPPED_TAG, it.tag).apply() }
					Updater.dismiss()
				}
				if (downloadJob?.isActive == true) showProgress(progressBar.progress) else showOffer()
			}
			alert.show()
		}

		fun close() {
			if (alert.isShowing) alert.dismiss()
		}

		private fun positive() = alert.getButton(AlertDialog.BUTTON_POSITIVE)
		private fun negative() = alert.getButton(AlertDialog.BUTTON_NEGATIVE)
		private fun neutral() = alert.getButton(AlertDialog.BUTTON_NEUTRAL)

		private fun showOffer() {
			message.text = activity.getString(R.string.pickyfin_update_message, update?.version.orEmpty(), BuildConfig.VERSION_NAME)
			hint.text = activity.getString(R.string.pickyfin_update_hint)
			hint.visibility = View.VISIBLE
			progressBar.visibility = View.GONE
			error.visibility = View.GONE
			positive().apply {
				setText(if (installer != null) R.string.pickyfin_update_install else R.string.pickyfin_update_now)
				visibility = View.VISIBLE
				requestFocus()
			}
			negative().setText(R.string.pickyfin_update_later)
			neutral().visibility = View.VISIBLE
		}

		fun showProgress(progress: Int) {
			if (!alert.isShowing) return
			val wasDownloading = progressBar.visibility == View.VISIBLE
			message.text = activity.getString(R.string.pickyfin_update_downloading_progress, progress)
			progressBar.progress = progress
			progressBar.visibility = View.VISIBLE
			hint.visibility = View.GONE
			error.visibility = View.GONE
			if (!wasDownloading) {
				positive().visibility = View.GONE
				neutral().visibility = View.GONE
				negative().apply {
					setText(R.string.pickyfin_update_cancel)
					requestFocus()
				}
			}
		}

		fun showReady() {
			if (!alert.isShowing) return
			showOffer()
			message.text = activity.getString(R.string.pickyfin_update_ready, update?.version.orEmpty())
		}

		fun showError(text: String) {
			if (!alert.isShowing) return
			showOffer()
			error.text = text
			error.visibility = View.VISIBLE
			if (installer == null) positive().setText(R.string.pickyfin_update_retry)
			positive().requestFocus()
		}
	}

	/** Same scheme as the build's version code: 0.19.10-pickyfin.2 -> 191002. */
	internal fun versionCodeOf(version: String): Int = try {
		getVersionCode(version)
	} catch (error: Exception) {
		0
	}

	private fun getVersionCode(versionName: String): Int {
		val core = versionName.substringBefore('-')
		val preRelease = versionName.substringAfter('-', "").ifBlank { null }
		val (major, minor, patch) = core.split('.').map { it.toInt() }.let { Triple(it[0], it[1], it[2]) }
		val build = preRelease?.substringAfter('.')?.toIntOrNull() ?: 99
		return major * 1000000 + minor * 10000 + patch * 100 + build
	}
}
