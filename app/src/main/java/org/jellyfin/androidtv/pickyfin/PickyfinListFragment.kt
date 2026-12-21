package org.jellyfin.androidtv.pickyfin

import android.os.Bundle
import android.view.KeyEvent
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageView
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.lazy.grid.rememberLazyGridState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.fragment.app.Fragment
import androidx.fragment.compose.content
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.launch
import org.jellyfin.androidtv.constant.CustomMessage
import org.jellyfin.androidtv.data.repository.CustomMessageRepository
import org.jellyfin.androidtv.data.service.BackgroundService
import org.jellyfin.androidtv.ui.composable.AsyncImage
import org.jellyfin.androidtv.ui.composable.item.ItemCard
import org.jellyfin.androidtv.ui.composable.item.ItemCardBaseItemOverlay
import org.jellyfin.androidtv.ui.itemhandling.BaseItemDtoBaseRowItem
import org.jellyfin.androidtv.ui.navigation.Destinations
import org.jellyfin.androidtv.ui.navigation.NavigationRepository
import org.jellyfin.androidtv.ui.navigation.fragmentDestination
import org.jellyfin.androidtv.util.KeyProcessor
import org.jellyfin.androidtv.util.apiclient.getUrl
import org.jellyfin.androidtv.util.apiclient.itemImages
import org.jellyfin.sdk.api.client.ApiClient
import org.jellyfin.sdk.model.api.BaseItemDto
import org.jellyfin.sdk.model.api.ImageType
import org.koin.android.ext.android.inject
import org.koin.compose.koinInject
import timber.log.Timber
import java.util.UUID

/**
 * A whole Letterboxd list ("See all" on its shelf, or picked on the Lists page): every film of
 * it in the library as a wall of posters, in the list's order, watched ones too (with their mark).
 */
class PickyfinListFragment : Fragment(), View.OnKeyListener {
	private val api by inject<ApiClient>()
	private val navigationRepository by inject<NavigationRepository>()
	private val backgroundService by inject<BackgroundService>()
	private val customMessageRepository by inject<CustomMessageRepository>()
	private val keyProcessor by inject<KeyProcessor>()

	// Kept while a film's details are open, so coming back shows the page at once
	private var items by mutableStateOf<List<BaseItemDto>?>(null)
	private var focused: UUID? = null

	override fun onCreateView(inflater: LayoutInflater, container: ViewGroup?, savedInstanceState: Bundle?) = content {
		val args = requireArguments()
		val shelf = remember { PickyfinShelves.current(args.getString(ARG_KIND).orEmpty())?.findList(args.getString(ARG_SHELF).orEmpty()) }
		// Again on every return: something may have been watched
		LaunchedEffect(shelf) { lifecycle.repeatOnLifecycle(Lifecycle.State.RESUMED) { load() } }

		val byId = remember(items) { items.orEmpty().associateBy { it.id } }
		ListScreen(
			title = shelf?.title.orEmpty().removePrefix(CONTINUE_PREFIX),
			titles = remember(items) { items?.map { ListTitle(it.id, it.name.orEmpty(), it.userData?.played == true) } },
			gridState = rememberLazyGridState(),
			focusId = focused,
			onFocus = { id ->
				focused = id
				byId[id]?.let(backgroundService::setBackground)
			},
			onOpen = { navigationRepository.navigate(Destinations.itemDetails(it)) },
			onLongPress = { menu(KeyEvent.KEYCODE_MENU) },
			poster = { id, modifier -> byId[id]?.let { ItemPoster(it, modifier) } },
		)
	}

	override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
		super.onViewCreated(view, savedInstanceState)
		// Marked watched or a favourite from the menu
		viewLifecycleOwner.lifecycleScope.launch {
			customMessageRepository.message.filter { it == CustomMessage.RefreshCurrentItem }.collect { load() }
		}
	}

	private suspend fun load() {
		val args = requireArguments()
		val set = PickyfinShelves.current(args.getString(ARG_KIND).orEmpty())
		val shelf = set?.findList(args.getString(ARG_SHELF).orEmpty())
		if (set == null || shelf == null) {
			items = items.orEmpty()
			return
		}
		val whole = shelf.copy(items = shelf.all, keepWatched = true)
		try {
			items = PickyfinShelves.load(api, whole, set.inLibrary(whole, args.getString(ARG_LIBRARY)?.let(UUID::fromString)))
		} catch (error: CancellationException) {
			throw error
		} catch (error: Exception) {
			Timber.w(error, "Pickyfin: list ${shelf.key} not loaded")
			items = items.orEmpty()
		}
	}

	private fun menu(keyCode: Int): Boolean {
		val item = items?.firstOrNull { it.id == focused } ?: return false
		return keyProcessor.handleKey(keyCode, BaseItemDtoBaseRowItem(item), requireActivity())
	}

	override fun onKey(v: View?, keyCode: Int, event: KeyEvent?): Boolean =
		event?.action == KeyEvent.ACTION_UP && menu(keyCode)

	companion object {
		private const val ARG_KIND = "pickyfin_kind"
		private const val ARG_SHELF = "pickyfin_shelf"
		private const val ARG_LIBRARY = "pickyfin_library"
		private const val CONTINUE_PREFIX = "Continue: "

		fun destination(kind: String, shelf: Shelf, library: UUID?) = fragmentDestination<PickyfinListFragment> {
			putString(ARG_KIND, kind)
			putString(ARG_SHELF, shelf.key)
			library?.let { putString(ARG_LIBRARY, it.toString()) }
		}
	}
}

@Composable
private fun ItemPoster(item: BaseItemDto, modifier: Modifier) = ItemCard(
	image = {
		val api = koinInject<ApiClient>()
		val image = item.itemImages[ImageType.PRIMARY]
		BoxWithConstraints {
			AsyncImage(
				url = image?.getUrl(api, maxWidth = constraints.maxWidth),
				blurHash = image?.blurHash,
				aspectRatio = 2f / 3f,
				scaleType = ImageView.ScaleType.CENTER_CROP,
				modifier = Modifier.fillMaxSize(),
			)
		}
	},
	overlay = { ItemCardBaseItemOverlay(item) },
	modifier = modifier,
)
