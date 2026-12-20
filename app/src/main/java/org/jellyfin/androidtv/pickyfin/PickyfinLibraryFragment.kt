package org.jellyfin.androidtv.pickyfin

import android.os.Bundle
import android.view.View
import androidx.leanback.widget.ArrayObjectAdapter
import androidx.leanback.widget.HeaderItem
import androidx.leanback.widget.ListRow
import androidx.leanback.widget.Row
import kotlinx.serialization.json.Json
import org.jellyfin.androidtv.R
import org.jellyfin.androidtv.auth.repository.UserRepository
import org.jellyfin.androidtv.constant.ChangeTriggerType
import androidx.leanback.widget.OnItemViewClickedListener
import org.jellyfin.androidtv.ui.GridButton
import org.jellyfin.androidtv.ui.itemhandling.GridButtonBaseRowItem
import org.jellyfin.androidtv.ui.navigation.NavigationRepository
import org.jellyfin.androidtv.ui.browsing.BrowseRowDef
import org.jellyfin.androidtv.ui.browsing.BrowsingUtils
import org.jellyfin.androidtv.ui.browsing.EnhancedBrowseFragment
import org.jellyfin.androidtv.ui.browsing.RowLoader
import org.jellyfin.androidtv.ui.navigation.fragmentDestination
import org.jellyfin.androidtv.ui.presentation.GridButtonPresenter
import org.jellyfin.androidtv.ui.presentation.MutableObjectAdapter
import org.jellyfin.androidtv.constant.Extras
import org.jellyfin.sdk.api.client.ApiClient
import org.jellyfin.sdk.model.api.BaseItemDto
import org.jellyfin.sdk.model.api.BaseItemKind
import org.jellyfin.sdk.model.api.CollectionType
import org.koin.android.ext.android.inject
import java.time.LocalTime
import kotlin.random.Random

/**
 * A Movies or Shows library as Pickyfin shows it: Random, the whole library, genres and A–Z at
 * the top, then Continue watching (and Next up), then this visit's shelves (PickyfinShelves).
 * Built on Jellyfin's own library page, so cards, clicks and the details header work the same.
 * A visit's shelves stay while the page is open (back from a film's details shows the same);
 * the next visit picks new ones.
 */
class PickyfinLibraryFragment : EnhancedBrowseFragment() {
	private val api by inject<ApiClient>()
	private val userRepository by inject<UserRepository>()
	private val navigationRepository by inject<NavigationRepository>()
	private var addedShelves = false
	private var kind: String? = null

	override fun setupQueries(rowLoader: RowLoader) {
		val folder = mFolder
		if (folder == null) {
			rowLoader.loadRows(mRows)
			return
		}
		val series = folder.collectionType == CollectionType.TVSHOWS
		if (series) {
			mRows.add(BrowseRowDef(getString(R.string.lbl_continue_watching), BrowsingUtils.createResumeItemsRequest(folder.id, BaseItemKind.EPISODE), 0, arrayOf(ChangeTriggerType.TvPlayback)))
			mRows.add(BrowseRowDef(getString(R.string.lbl_next_up), BrowsingUtils.createGetNextUpRequest(folder.id), arrayOf(ChangeTriggerType.TvPlayback)))
		} else {
			mRows.add(BrowseRowDef(getString(R.string.lbl_continue_watching), BrowsingUtils.createResumeItemsRequest(folder.id, BaseItemKind.MOVIE), 0, arrayOf(ChangeTriggerType.MoviePlayback)))
		}
		rowLoader.loadRows(mRows)
		kind = if (series) PickyfinShelves.SERIES else PickyfinShelves.MOVIES
		addShelves(folder, kind!!)
	}

	private fun addShelves(folder: BaseItemDto, kind: String) {
		if (addedShelves) return
		val set = PickyfinShelves.current(kind) ?: return
		val user = userRepository.currentUser.value?.id ?: return
		val context = requireContext()
		val shown = PickyfinShelves.visit(set, Random.Default, LocalTime.now().hour, PickyfinShelves.recent(context, user, kind))
		PickyfinShelves.remember(context, user, kind, shown)
		for (shelf in shown) PickyfinShelves.addRow(context, api, mRowsAdapter, mCardPresenter, set, shelf, parentId = folder.id)
		addedShelves = true
	}

	/** The buttons, at the top: Random first (it matters most), then the whole library, genres and A–Z. */
	override fun addAdditionalRows(rowAdapter: MutableObjectAdapter<Row>) {
		val kind = itemType ?: return
		val buttons = ArrayObjectAdapter(GridButtonPresenter())
		buttons.add(GridButton(RANDOM, getString(R.string.random)))
		buttons.add(GridButton(GRID, getString(if (kind == BaseItemKind.SERIES) R.string.pickyfin_all_shows else R.string.pickyfin_all_movies)))
		buttons.add(GridButton(GENRES, getString(R.string.lbl_genres)))
		buttons.add(GridButton(BY_LETTER, getString(R.string.lbl_by_letter)))
		val set = PickyfinShelves.current(if (kind == BaseItemKind.SERIES) PickyfinShelves.SERIES else PickyfinShelves.MOVIES)
		if (set != null && set.lists.any { set.inLibrary(it, mFolder?.id).isNotEmpty() })
			buttons.add(GridButton(PickyfinShelves.LISTS, getString(R.string.pickyfin_lists)))
		rowAdapter.add(0, ListRow(HeaderItem(getString(R.string.lbl_views)), buttons))
	}

	override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
		super.onViewCreated(view, savedInstanceState)
		// "See all" at the end of a list's shelf: the whole list
		mClickedListener.registerListener(OnItemViewClickedListener { _, item, _, _ ->
			val kind = kind ?: return@OnItemViewClickedListener
			if (item is GridButton && item.id == PickyfinShelves.LISTS)
				navigationRepository.navigate(PickyfinListsFragment.destination(kind, mFolder?.id))
			val button = (item as? GridButtonBaseRowItem)?.gridButton as? SeeAllButton ?: return@OnItemViewClickedListener
			navigationRepository.navigate(PickyfinListFragment.destination(kind, button.shelf, button.library))
		})
		// Start on the first row below the buttons, once the rows had a moment to load
		view.postDelayed({
			if (isAdded && mRowsFragment != null && mRowsFragment.selectedPosition == 0 && mRowsAdapter.size() > 1)
				mRowsFragment.setSelectedPosition(1, false)
		}, FOCUS_DELAY_MS)
	}

	companion object {
		private const val FOCUS_DELAY_MS = 700L

		/** Pickyfin's page for a Movies or Shows library. */
		fun destination(item: BaseItemDto) = fragmentDestination<PickyfinLibraryFragment> {
			putString(Extras.Folder, Json.encodeToString(BaseItemDto.serializer(), item))
		}

		/** Pickyfin has shelves for this library's kind (Movies or Shows). */
		fun hasShelves(item: BaseItemDto): Boolean = when (item.collectionType) {
			CollectionType.MOVIES -> PickyfinShelves.current(PickyfinShelves.MOVIES) != null
			CollectionType.TVSHOWS -> PickyfinShelves.current(PickyfinShelves.SERIES) != null
			else -> false
		}
	}
}
