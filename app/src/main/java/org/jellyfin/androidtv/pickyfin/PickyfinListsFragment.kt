package org.jellyfin.androidtv.pickyfin

import android.os.Bundle
import android.view.LayoutInflater
import android.view.ViewGroup
import android.widget.ImageView
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.fragment.app.Fragment
import androidx.fragment.compose.content
import org.jellyfin.androidtv.R
import org.jellyfin.androidtv.data.service.BackgroundService
import org.jellyfin.androidtv.ui.base.JellyfinTheme
import org.jellyfin.androidtv.ui.composable.AsyncImage
import org.jellyfin.androidtv.ui.navigation.NavigationRepository
import org.jellyfin.androidtv.ui.navigation.fragmentDestination
import org.jellyfin.sdk.api.client.ApiClient
import org.jellyfin.sdk.api.client.extensions.imageApi
import org.jellyfin.sdk.model.api.ImageType
import org.koin.android.ext.android.inject
import org.koin.compose.koinInject
import java.util.UUID

/**
 * Every Letterboxd list with titles in this library ("Lists" on the library page), under the
 * sections of Letterboxd's list directory, with how many are seen; started lists come first.
 * Picking one opens it whole ([PickyfinListFragment]); coming back finds the same place again.
 */
class PickyfinListsFragment : Fragment() {
	private val navigationRepository by inject<NavigationRepository>()
	private val backgroundService by inject<BackgroundService>()

	override fun onCreateView(inflater: LayoutInflater, container: ViewGroup?, savedInstanceState: Bundle?) = content {
		val kind = requireArguments().getString(ARG_KIND).orEmpty()
		val library = requireArguments().getString(ARG_LIBRARY)?.let(UUID::fromString)
		val groups = remember {
			PickyfinShelves.current(kind)?.let { listGroups(it, library, getString(R.string.pickyfin_lists_started), getString(R.string.pickyfin_lists)) }.orEmpty()
		}
		var selected by rememberSaveable { mutableStateOf<String?>(null) }
		var opened by rememberSaveable { mutableStateOf<String?>(null) }
		ListsScreen(
			groups = groups,
			selected = selected,
			onSelect = { selected = it },
			gridState = rememberLazyGridState(),
			focusKey = opened,
			onOpen = { card, list ->
				opened = card
				navigationRepository.navigate(PickyfinListFragment.destination(kind, list, library))
			},
			poster = { item, modifier -> Poster(item, modifier) },
		)
	}

	override fun onResume() {
		super.onResume()
		backgroundService.clearBackgrounds()
	}

	companion object {
		private const val ARG_KIND = "pickyfin_kind"
		private const val ARG_LIBRARY = "pickyfin_library"

		fun destination(kind: String, library: UUID?) = fragmentDestination<PickyfinListsFragment> {
			putString(ARG_KIND, kind)
			library?.let { putString(ARG_LIBRARY, it.toString()) }
		}
	}
}

/** A title's poster, known by its id alone. */
@Composable
private fun Poster(item: UUID, modifier: Modifier) = BoxWithConstraints(modifier.background(JellyfinTheme.colorScheme.surface)) {
	val api = koinInject<ApiClient>()
	val width = constraints.maxWidth
	AsyncImage(
		url = remember(item, width) { api.imageApi.getItemImageUrl(itemId = item, imageType = ImageType.PRIMARY, maxWidth = width) },
		aspectRatio = 2f / 3f,
		scaleType = ImageView.ScaleType.CENTER_CROP,
		modifier = Modifier.fillMaxSize(),
	)
}
