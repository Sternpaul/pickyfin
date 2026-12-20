package org.jellyfin.androidtv.pickyfin

import android.os.Bundle
import android.view.View
import androidx.leanback.widget.ArrayObjectAdapter
import androidx.leanback.widget.HeaderItem
import androidx.leanback.widget.ListRow
import androidx.leanback.widget.OnItemViewClickedListener
import androidx.leanback.widget.Row
import org.jellyfin.androidtv.R
import org.jellyfin.androidtv.ui.GridButton
import org.jellyfin.androidtv.ui.browsing.EnhancedBrowseFragment
import org.jellyfin.androidtv.ui.browsing.RowLoader
import org.jellyfin.androidtv.ui.navigation.NavigationRepository
import org.jellyfin.androidtv.ui.navigation.fragmentDestination
import org.jellyfin.androidtv.ui.presentation.GridButtonPresenter
import org.jellyfin.androidtv.ui.presentation.MutableObjectAdapter
import org.koin.android.ext.android.inject
import java.util.UUID

/**
 * Every Letterboxd list with titles in this library ("Lists" on the library page), a row per
 * section as Letterboxd's list directory has them, each list a card with how many are seen.
 * Picking one opens it whole ([PickyfinListFragment]). Lists someone has started come first.
 */
class PickyfinListsFragment : EnhancedBrowseFragment() {
	private val navigationRepository by inject<NavigationRepository>()

	private class ListButton(val shelf: Shelf, text: String) : GridButton(PickyfinShelves.SEE_ALL, text, R.drawable.ic_grid)

	override fun setupViews() {
		showViews = false
	}

	override fun setupQueries(rowLoader: RowLoader) {
		rowLoader.loadRows(mRows)
		val kind = requireArguments().getString(ARG_KIND) ?: return
		val set = PickyfinShelves.current(kind) ?: return
		val library = library()
		data class Entry(val shelf: Shelf, val count: Int, val seen: Int?)
		val entries = set.lists.mapNotNull { list ->
			val count = set.inLibrary(list.copy(items = list.all), library).size
			if (count == 0) return@mapNotNull null
			// "seen/count" from the server is over all libraries: only shown when it's this one's too
			val (seen, total) = list.progress?.split('/')?.mapNotNull(String::toIntOrNull)?.takeIf { it.size == 2 } ?: listOf(0, -1)
			Entry(list, count, seen.takeIf { total == count })
		}
		fun row(title: String, of: List<Entry>) {
			if (of.isEmpty()) return
			val buttons = ArrayObjectAdapter(GridButtonPresenter(CARD_WIDTH, CARD_IMAGE))
			for (e in of) {
				val count = if (e.seen != null && e.seen > 0) getString(R.string.pickyfin_list_count_seen, e.seen, e.count)
				else getString(R.string.pickyfin_list_count, e.count)
				buttons.add(ListButton(e.shelf, "${e.shelf.title}\n$count"))
			}
			mRowsAdapter.add(ListRow(HeaderItem(title), buttons))
		}
		val started = entries.filter { (it.seen ?: 0) > 0 && it.seen!! < it.count }.sortedByDescending { it.seen!! / it.count.toDouble() }
		row(getString(R.string.pickyfin_lists_started), started)
		for ((section, of) in entries.groupBy { it.shelf.family }) row(section.ifBlank { getString(R.string.pickyfin_lists) }, of)
	}

	override fun addAdditionalRows(rowAdapter: MutableObjectAdapter<Row>) = Unit

	override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
		super.onViewCreated(view, savedInstanceState)
		mClickedListener.registerListener(OnItemViewClickedListener { _, item, _, _ ->
			val list = (item as? ListButton)?.shelf ?: return@OnItemViewClickedListener
			val kind = requireArguments().getString(ARG_KIND) ?: return@OnItemViewClickedListener
			navigationRepository.navigate(PickyfinListFragment.destination(kind, list, library()))
		})
	}

	private fun library() = requireArguments().getString(ARG_LIBRARY)?.let(UUID::fromString)

	companion object {
		private const val ARG_KIND = "pickyfin_kind"
		private const val ARG_LIBRARY = "pickyfin_library"
		private const val CARD_WIDTH = 220
		private const val CARD_IMAGE = 70

		fun destination(kind: String, library: UUID?) = fragmentDestination<PickyfinListsFragment> {
			putString(ARG_KIND, kind)
			library?.let { putString(ARG_LIBRARY, it.toString()) }
		}
	}
}
