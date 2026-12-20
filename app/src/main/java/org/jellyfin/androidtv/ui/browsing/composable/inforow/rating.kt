package org.jellyfin.androidtv.ui.browsing.composable.inforow

import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.res.vectorResource
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.remember
import androidx.compose.runtime.getValue
import androidx.compose.runtime.collectAsState
import org.jellyfin.androidtv.R
import org.jellyfin.androidtv.pickyfin.PickyfinScores
import org.jellyfin.sdk.model.api.BaseItemDto
import org.koin.compose.koinInject
import org.jellyfin.androidtv.ui.base.Text
import java.text.NumberFormat

/**
 * A community rating item in the [BaseItemInfoRow].
 *
 * @param communityRating Between 0f and 1f.
 */
@Composable
fun InfoRowCommunityRating(communityRating: Float) {
	InfoRowItem(
		icon = ImageVector.vectorResource(R.drawable.ic_star),
		iconTint = Color(0xFFEECE55),
		contentDescription = stringResource(R.string.lbl_community_rating),
	) {
		Text(String.format("%.1f", communityRating * 10f))
	}
}

private const val CRITIC_RATING_FRESH = 0.6f

/**
 * A critic rating item in the [BaseItemInfoRow].
 *
 * @param criticRating Between 0f and 1f.
 */
@Composable
fun InfoRowCriticRating(criticRating: Float) {
	InfoRowItem(
		icon = when {
			criticRating >= CRITIC_RATING_FRESH -> ImageVector.vectorResource(R.drawable.ic_rt_fresh)
			else -> ImageVector.vectorResource(R.drawable.ic_rt_rotten)
		},
		iconTint = Color.Unspecified,
		contentDescription = stringResource(R.string.lbl_critic_rating),
	) {
		Text(NumberFormat.getPercentInstance().format(criticRating))
	}
}

/**
 * A parental rating item in the [BaseItemInfoRow].
 */
@Composable
fun InfoRowParentalRating(parentalRating: String) {
	InfoRowItem(
		contentDescription = stringResource(R.string.lbl_rating),
		colors = InfoRowColors.Default,
	) {
		Text(parentalRating)
	}
}

/**
 * Scores from Pickyfin Server for the details screen: the Letterboxd rating, and
 * Rotten Tomatoes when Jellyfin has no critic rating. Shows nothing when the
 * server isn't there or doesn't know the film.
 */
@Composable
fun PickyfinInfoRowScores(item: BaseItemDto) {
	val scores = koinInject<PickyfinScores>()
	val ratings by scores.ratings.collectAsState()
	LaunchedEffect(item.id) { scores.refreshIfDue() }
	val found = ratings[item.id]

	found?.letterboxd?.let { rating ->
		InfoRowItem(
			icon = ImageVector.vectorResource(R.drawable.ic_letterboxd),
			iconTint = Color.Unspecified,
			contentDescription = stringResource(R.string.pickyfin_letterboxd_rating),
		) {
			Text(String.format("%.1f", rating))
		}
	}
	if (item.criticRating == null) found?.rottenTomatoes?.let { InfoRowCriticRating(it / 100f) }
}

/**
 * The best Letterboxd list the title is on, from Pickyfin Server (e.g. "#12 Top 100 German
 * Films"), and how many more it's on. Nothing when it's on none or Pickyfin isn't there.
 */
@Composable
fun PickyfinInfoRowLists(item: BaseItemDto) {
	val data = koinInject<org.jellyfin.androidtv.pickyfin.PickyfinData>()
	val lists = remember(item.id) { data.current()?.lists(item.id).orEmpty() }
	val (name, place) = lists.firstOrNull() ?: return
	InfoRowItem(contentDescription = stringResource(R.string.pickyfin_on_lists)) {
		Text(buildString {
			if (place > 0) append("#").append(place).append(' ')
			append(name)
			if (lists.size > 1) append("  +").append(lists.size - 1)
		})
	}
}
