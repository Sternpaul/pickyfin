package org.jellyfin.androidtv.pickyfin

import androidx.leanback.widget.Row
import org.jellyfin.androidtv.R
import org.jellyfin.androidtv.ui.browsing.EnhancedBrowseFragment
import org.jellyfin.androidtv.ui.browsing.RowLoader
import org.jellyfin.androidtv.ui.navigation.fragmentDestination
import org.jellyfin.androidtv.ui.presentation.MutableObjectAdapter
import org.jellyfin.sdk.api.client.ApiClient
import org.koin.android.ext.android.inject
import java.util.UUID

/**
 * A whole Letterboxd list ("See all" on its shelf): every film of it in the library, in the
 * list's order, watched ones too (with their mark), in rows of [PER_ROW]. Built on Jellyfin's
 * browse page like the library page, so cards, clicks and the details header work the same.
 */
class PickyfinListFragment : EnhancedBrowseFragment() {
	private val api by inject<ApiClient>()

	override fun setupViews() {
		showViews = false
	}

	override fun setupQueries(rowLoader: RowLoader) {
		rowLoader.loadRows(mRows)
		val args = requireArguments()
		val kind = args.getString(ARG_KIND) ?: return
		val set = PickyfinShelves.current(kind) ?: return
		val shelf = set.findList(args.getString(ARG_SHELF) ?: return) ?: return
		val library = args.getString(ARG_LIBRARY)?.let(UUID::fromString)
		val ids = set.inLibrary(shelf.copy(items = shelf.all), library)
		val name = shelf.title.removePrefix(CONTINUE_PREFIX)
		ids.chunked(PER_ROW).forEachIndexed { i, chunk ->
			val from = i * PER_ROW + 1
			var title = getString(R.string.pickyfin_list_part, name, from, from + chunk.size - 1, ids.size)
			if (i == 0 && shelf.progress != null) title += "  ·  " + getString(R.string.pickyfin_list_seen, shelf.progress)
			val part = Shelf("${shelf.key}#$i", title, shelf.family, 1.0, chunk, keepWatched = true)
			PickyfinShelves.addRow(requireContext(), api, mRowsAdapter, mCardPresenter, set, part)
		}
	}

	override fun addAdditionalRows(rowAdapter: MutableObjectAdapter<Row>) = Unit

	companion object {
		private const val ARG_KIND = "pickyfin_kind"
		private const val ARG_SHELF = "pickyfin_shelf"
		private const val ARG_LIBRARY = "pickyfin_library"
		private const val PER_ROW = 10
		private const val CONTINUE_PREFIX = "Continue: "

		fun destination(kind: String, shelf: Shelf, library: UUID?) = fragmentDestination<PickyfinListFragment> {
			putString(ARG_KIND, kind)
			putString(ARG_SHELF, shelf.key)
			library?.let { putString(ARG_LIBRARY, it.toString()) }
		}
	}
}
