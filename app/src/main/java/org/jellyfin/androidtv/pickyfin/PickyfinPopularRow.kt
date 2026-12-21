package org.jellyfin.androidtv.pickyfin

import android.content.Context
import androidx.leanback.widget.Row
import org.jellyfin.androidtv.R
import org.jellyfin.androidtv.auth.repository.UserRepository
import org.jellyfin.androidtv.ui.home.HomeFragmentLatestRow
import org.jellyfin.androidtv.ui.home.HomeFragmentRow
import org.jellyfin.androidtv.ui.presentation.CardPresenter
import org.jellyfin.androidtv.ui.presentation.MutableObjectAdapter
import org.jellyfin.sdk.api.client.ApiClient
import org.jellyfin.sdk.model.api.BaseItemDto
import org.jellyfin.sdk.model.api.CollectionType
import org.koin.core.context.GlobalContext

/**
 * The home screen's "Recently added in …" rows, Pickyfin's way: a Movies library shows
 * Letterboxd's popular films this week, a Shows library the series trending this week (TMDB),
 * each in that order and as far as they're in the library, watched ones too; a library with
 * none of them gets no row. Where Pickyfin Server wrote nothing (or for other kinds of
 * libraries) it stays Jellyfin's "Recently added" row.
 */
class PickyfinPopularRow(
	private val userRepository: UserRepository,
	private val userViews: Collection<BaseItemDto>,
) : HomeFragmentRow {
	override fun addToRowsAdapter(context: Context, cardPresenter: CardPresenter, rowsAdapter: MutableObjectAdapter<Row>) {
		val api = GlobalContext.getOrNull()?.getOrNull<ApiClient>()
		val excluded = userRepository.currentUser.value?.configuration?.latestItemsExcludes.orEmpty()
		val views = userViews.filterNot { it.id in excluded }
		val movieLibraries = views.count { it.collectionType == CollectionType.MOVIES }
		val showLibraries = views.count { it.collectionType == CollectionType.TVSHOWS }

		for (view in views) {
			val (kind, several, named) = when (view.collectionType) {
				CollectionType.MOVIES -> Triple(PickyfinShelves.MOVIES, movieLibraries > 1, R.string.pickyfin_popular_in)
				CollectionType.TVSHOWS -> Triple(PickyfinShelves.SERIES, showLibraries > 1, R.string.pickyfin_trending_in)
				else -> Triple(null, false, 0)
			}
			val set = kind?.let { PickyfinShelves.current(it) }
			val popular = set?.find("popular")
			if (api == null || set == null || popular == null) {
				HomeFragmentLatestRow(userRepository, listOf(view)).addToRowsAdapter(context, cardPresenter, rowsAdapter)
				continue
			}
			// None of this week's popular ones in this library: no row (not "Recently added" either)
			if (set.inLibrary(popular, view.id).isEmpty()) continue
			val title = if (several) context.getString(named, view.name.orEmpty()) else context.getString(if (kind == PickyfinShelves.SERIES) R.string.pickyfin_trending else R.string.pickyfin_popular)
			PickyfinShelves.addRow(context, api, rowsAdapter, cardPresenter, set, popular, title, parentId = view.id)
		}
	}
}
