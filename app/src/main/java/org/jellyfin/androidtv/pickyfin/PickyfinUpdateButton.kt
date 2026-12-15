package org.jellyfin.androidtv.pickyfin

import androidx.compose.foundation.layout.size
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import org.jellyfin.androidtv.BuildConfig
import org.jellyfin.androidtv.R
import org.jellyfin.androidtv.ui.base.CircularProgressIndicator
import org.jellyfin.androidtv.ui.base.Icon
import org.jellyfin.androidtv.ui.base.Text
import org.jellyfin.androidtv.ui.base.list.ListButton

/**
 * "Check for updates", in Settings and in Settings -> About: checks GitHub for a newer
 * Pickyfin right away; an update opens the update dialog. Always shown, so a build that
 * can't update itself (built without an update repository) says so instead of hiding it.
 */
@Composable
fun PickyfinUpdateButton() {
	val context = LocalContext.current
	val status by Updater.status.collectAsState()

	ListButton(
		leadingContent = {
			if (status == Updater.Status.Checking) CircularProgressIndicator(modifier = Modifier.size(20.dp))
			else Icon(painterResource(R.drawable.ic_download), contentDescription = null)
		},
		headingContent = { Text(stringResource(R.string.pickyfin_update_check_title)) },
		captionContent = {
			Text(
				if (!Updater.enabled) stringResource(R.string.pickyfin_update_unavailable, BuildConfig.VERSION_NAME)
				else when (val current = status) {
					Updater.Status.Idle -> stringResource(R.string.pickyfin_update_check_version, BuildConfig.VERSION_NAME)
					Updater.Status.Checking -> stringResource(R.string.pickyfin_update_checking)
					Updater.Status.UpToDate -> stringResource(R.string.pickyfin_update_up_to_date, BuildConfig.VERSION_NAME)
					is Updater.Status.Available -> stringResource(R.string.pickyfin_update_available, current.version)
					is Updater.Status.Failed -> current.message
				}
			)
		},
		onClick = { Updater.checkNow(context) },
	)
}
