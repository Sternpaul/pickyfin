package org.jellyfin.androidtv.pickyfin

import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.focusGroup
import androidx.compose.foundation.gestures.BringIntoViewSpec
import androidx.compose.foundation.gestures.LocalBringIntoViewSpec
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsFocusedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.GridItemSpan
import androidx.compose.foundation.lazy.grid.LazyGridState
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusDirection
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.focus.focusRestorer
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.res.vectorResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.zIndex
import kotlinx.coroutines.launch
import org.jellyfin.androidtv.R
import org.jellyfin.androidtv.ui.base.CircularProgressIndicator
import org.jellyfin.androidtv.ui.base.Icon
import org.jellyfin.androidtv.ui.base.JellyfinTheme
import org.jellyfin.androidtv.ui.base.Text
import org.jellyfin.androidtv.ui.base.button.ButtonBase
import org.jellyfin.androidtv.ui.base.button.ButtonDefaults
import org.jellyfin.design.Tokens
import java.util.UUID

private const val LIST_COLUMNS = 4
private const val POSTER_COLUMNS = 7
private const val POSTERS_ON_CARD = 4
private const val POSTER_ASPECT = 2f / 3f
private const val FOCUS_SCALE = 1.05f

/** A list on the Lists page. [seen] is null when it isn't known for this library alone. */
data class ListEntry(val shelf: Shelf, val items: List<UUID>, val seen: Int?) {
	val count get() = items.size
	val started get() = seen != null && seen in 1 until count
}

/** One group of the Lists page: the lists someone started, or a section of the directory. */
data class ListGroup(val key: String, val title: String, val lists: List<ListEntry>)

/** The page's groups: started lists first (nearly done ones before others), then the sections. */
fun listGroups(set: ShelfSet, library: UUID?, startedTitle: String, otherTitle: String): List<ListGroup> {
	val entries = set.lists.mapNotNull { list ->
		val items = set.inLibrary(list.copy(items = list.all), library)
		if (items.isEmpty()) return@mapNotNull null
		// "seen/count" from the server is over all libraries: only used when it's this one's too
		val progress = list.progress?.split('/')?.mapNotNull(String::toIntOrNull)?.takeIf { it.size == 2 }
		ListEntry(list, items, progress?.get(0)?.takeIf { progress[1] == items.size })
	}
	return buildList {
		val started = entries.filter { it.started }.sortedByDescending { it.seen!! / it.count.toDouble() }
		if (started.isNotEmpty()) add(ListGroup("started", startedTitle, started))
		for ((section, of) in entries.groupBy { it.shelf.family }) add(ListGroup("s:$section", section.ifBlank { otherTitle }, of))
	}
}

/** Keeps the focused row a bit below the top, so the row above and its heading stay in sight. */
@OptIn(ExperimentalFoundationApi::class)
private val rowNearTop = object : BringIntoViewSpec {
	override fun calculateScrollDistance(offset: Float, size: Float, containerSize: Float): Float =
		offset - ((containerSize - size) * 0.3f).coerceAtLeast(0f)
}

/** Every list as a card with posters, a heading per group and buttons on top to show one group. */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun ListsScreen(
	groups: List<ListGroup>,
	selected: String?,
	onSelect: (String?) -> Unit,
	gridState: LazyGridState,
	/** The card to start on (the one last opened), or null for the first. */
	focusKey: String?,
	onOpen: (cardKey: String, list: Shelf) -> Unit,
	poster: @Composable (item: UUID, modifier: Modifier) -> Unit,
) = JellyfinTheme {
	val shown = remember(groups, selected) { groups.filter { it.key == selected }.ifEmpty { groups } }
	val total = remember(groups) { groups.flatMap { it.lists }.distinctBy { it.shelf.key }.size }
	val firstKey = groups.firstOrNull()?.let { cardKey(it, it.lists.first()) }
	val startKey = remember { focusKey?.takeIf { key -> shown.any { g -> g.lists.any { cardKey(g, it) == key } } } ?: firstKey }
	val startFocus = remember { FocusRequester() }
	val selectedChip = remember { FocusRequester() }
	val scope = rememberCoroutineScope()
	StartFocus(startFocus)

	Column(modifier = Modifier.fillMaxSize()) {
		ScreenTitle(stringResource(R.string.pickyfin_lists), stringResource(R.string.pickyfin_lists_total, total))
		LazyRow(
			horizontalArrangement = Arrangement.spacedBy(8.dp),
			contentPadding = PaddingValues(horizontal = 48.dp),
			modifier = Modifier
				.fillMaxWidth()
				.padding(bottom = 8.dp)
				.focusRestorer(selectedChip)
				.focusGroup(),
		) {
			items(listOf<ListGroup?>(null) + groups, key = { it?.key ?: "all" }) { group ->
				val active = group?.key == selected
				ButtonBase(
					onClick = {
						onSelect(group?.key)
						scope.launch { gridState.scrollToItem(0) }
					},
					colors = if (active) ButtonDefaults.colors(
						containerColor = JellyfinTheme.colorScheme.badge,
						contentColor = Color.White,
					) else ButtonDefaults.colors(),
					modifier = if (active) Modifier.focusRequester(selectedChip) else Modifier,
				) {
					Text(
						text = group?.title ?: stringResource(R.string.pickyfin_lists_all),
						fontSize = 13.sp,
						maxLines = 1,
						modifier = Modifier.padding(horizontal = 14.dp, vertical = 7.dp),
					)
				}
			}
		}
		CompositionLocalProvider(LocalBringIntoViewSpec provides rowNearTop) {
			LazyVerticalGrid(
				columns = GridCells.Fixed(LIST_COLUMNS),
				state = gridState,
				horizontalArrangement = Arrangement.spacedBy(16.dp),
				verticalArrangement = Arrangement.spacedBy(16.dp),
				contentPadding = PaddingValues(start = 48.dp, end = 48.dp, top = 8.dp, bottom = 48.dp),
				modifier = Modifier
					.fillMaxSize()
					.focusGroup(),
			) {
				for (group in shown) {
					item(key = "h:${group.key}", span = { GridItemSpan(maxLineSpan) }, contentType = "heading") {
						Text(
							text = group.title,
							color = JellyfinTheme.colorScheme.listHeader,
							fontSize = 16.sp,
							fontWeight = FontWeight.W600,
						)
					}
					items(group.lists, key = { cardKey(group, it) }, contentType = { "list" }) { entry ->
						val key = cardKey(group, entry)
						ListCard(
							entry = entry,
							poster = poster,
							onClick = { onOpen(key, entry.shelf) },
							modifier = if (key == startKey) Modifier.focusRequester(startFocus) else Modifier,
						)
					}
				}
			}
		}
	}
}

private fun cardKey(group: ListGroup, entry: ListEntry) = "${group.key}|${entry.shelf.key}"

@Composable
private fun ListCard(
	entry: ListEntry,
	poster: @Composable (UUID, Modifier) -> Unit,
	onClick: () -> Unit,
	modifier: Modifier = Modifier,
) = FocusCard(onClick = onClick, modifier = modifier) {
	Column(modifier = Modifier.background(JellyfinTheme.colorScheme.surface)) {
		Row(modifier = Modifier.fillMaxWidth()) {
			for (i in 0 until POSTERS_ON_CARD) {
				val box = Modifier
					.weight(1f)
					.aspectRatio(POSTER_ASPECT)
				val item = entry.items.getOrNull(i)
				if (item != null) poster(item, box) else Box(box)
			}
		}
		Column(
			verticalArrangement = Arrangement.spacedBy(4.dp),
			modifier = Modifier.padding(horizontal = 10.dp, vertical = 8.dp),
		) {
			Text(
				text = entry.shelf.title,
				color = JellyfinTheme.colorScheme.listHeadline,
				fontSize = 13.sp,
				lineHeight = 16.sp,
				fontWeight = FontWeight.W600,
				minLines = 2,
				maxLines = 2,
				overflow = TextOverflow.Ellipsis,
			)
			val seen = entry.seen ?: 0
			Text(
				text = if (seen > 0) stringResource(R.string.pickyfin_list_count_seen, seen, entry.count)
				else stringResource(R.string.pickyfin_list_count, entry.count),
				color = JellyfinTheme.colorScheme.listCaption,
				fontSize = 11.sp,
				maxLines = 1,
			)
			// Always there, so cards are equally high
			Box(
				modifier = Modifier
					.fillMaxWidth()
					.height(3.dp)
					.clip(RoundedCornerShape(2.dp))
					.background(if (seen > 0) JellyfinTheme.colorScheme.rangeControlBackground else Color.Transparent)
			) {
				if (seen > 0) Box(
					modifier = Modifier
						.fillMaxWidth(seen / entry.count.toFloat())
						.fillMaxHeight()
						.background(JellyfinTheme.colorScheme.rangeControlFill)
				)
			}
		}
	}
}

/** A title on a list's page. */
data class ListTitle(val id: UUID, val name: String, val seen: Boolean)

/** A whole list as a wall of posters in the list's order. [titles] is null while loading. */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun ListScreen(
	title: String,
	titles: List<ListTitle>?,
	gridState: LazyGridState,
	focusId: UUID?,
	onFocus: (UUID) -> Unit,
	onOpen: (UUID) -> Unit,
	onLongPress: (UUID) -> Unit,
	poster: @Composable (item: UUID, modifier: Modifier) -> Unit,
) = JellyfinTheme {
	Column(modifier = Modifier.fillMaxSize()) {
		val seen = titles?.count { it.seen } ?: 0
		ScreenTitle(
			title,
			when {
				titles == null -> ""
				seen > 0 -> stringResource(R.string.pickyfin_list_count_seen, seen, titles.size)
				else -> stringResource(R.string.pickyfin_list_count, titles.size)
			},
		)
		if (titles == null) {
			Box(contentAlignment = Alignment.Center, modifier = Modifier.fillMaxSize()) {
				CircularProgressIndicator(modifier = Modifier.size(48.dp))
			}
			return@Column
		}
		val startId = remember { focusId?.takeIf { id -> titles.any { it.id == id } } ?: titles.firstOrNull()?.id }
		val startFocus = remember { FocusRequester() }
		if (startId != null) StartFocus(startFocus)
		CompositionLocalProvider(LocalBringIntoViewSpec provides rowNearTop) {
			LazyVerticalGrid(
				columns = GridCells.Fixed(POSTER_COLUMNS),
				state = gridState,
				horizontalArrangement = Arrangement.spacedBy(14.dp),
				verticalArrangement = Arrangement.spacedBy(12.dp),
				contentPadding = PaddingValues(start = 48.dp, end = 48.dp, top = 8.dp, bottom = 48.dp),
				modifier = Modifier
					.fillMaxSize()
					.focusGroup(),
			) {
				items(titles, key = { it.id.toString() }) { item ->
					Column {
						FocusCard(
							onClick = { onOpen(item.id) },
							onLongClick = { onLongPress(item.id) },
							onFocus = { onFocus(item.id) },
							modifier = if (item.id == startId) Modifier.focusRequester(startFocus) else Modifier,
						) {
							poster(
								item.id,
								Modifier
									.fillMaxWidth()
									.aspectRatio(POSTER_ASPECT)
							)
						}
						Text(
							text = item.name,
							color = JellyfinTheme.colorScheme.listCaption,
							fontSize = 11.sp,
							maxLines = 1,
							overflow = TextOverflow.Ellipsis,
							textAlign = TextAlign.Center,
							modifier = Modifier
								.fillMaxWidth()
								.padding(top = 6.dp),
						)
					}
				}
			}
		}
	}
}

@Composable
private fun ScreenTitle(title: String, info: String) = Row(
	horizontalArrangement = Arrangement.spacedBy(16.dp),
	modifier = Modifier
		.fillMaxWidth()
		.padding(start = 48.dp, end = 48.dp, top = 27.dp, bottom = 12.dp),
) {
	Text(
		text = title,
		color = JellyfinTheme.colorScheme.listHeader,
		fontSize = 26.sp,
		fontWeight = FontWeight.W300,
		maxLines = 1,
		overflow = TextOverflow.Ellipsis,
		modifier = Modifier
			.weight(1f, fill = false)
			.alignByBaseline(),
	)
	Text(
		text = info,
		color = JellyfinTheme.colorScheme.listCaption,
		fontSize = 14.sp,
		maxLines = 1,
		modifier = Modifier.alignByBaseline(),
	)
}

/** Focuses the starting card once it's laid out; should it be off screen, whatever comes first. */
@Composable
private fun StartFocus(requester: FocusRequester) {
	val focusManager = LocalFocusManager.current
	LaunchedEffect(requester) {
		repeat(10) {
			withFrameNanos { }
			if (runCatching { requester.requestFocus() }.getOrDefault(false)) return@LaunchedEffect
		}
		focusManager.moveFocus(FocusDirection.Next)
	}
}

/** A card for the remote: slightly larger with a white edge while focused. */
@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun FocusCard(
	onClick: () -> Unit,
	modifier: Modifier = Modifier,
	onLongClick: (() -> Unit)? = null,
	onFocus: () -> Unit = {},
	content: @Composable () -> Unit,
) {
	val interactionSource = remember { MutableInteractionSource() }
	val focused by interactionSource.collectIsFocusedAsState()
	val shape = JellyfinTheme.shapes.medium
	Box(
		modifier = modifier
			.zIndex(if (focused) 1f else 0f)
			.graphicsLayer {
				val scale = if (focused) FOCUS_SCALE else 1f
				scaleX = scale
				scaleY = scale
			}
			.onFocusChanged { if (it.isFocused) onFocus() }
			.clip(shape)
			.combinedClickable(
				interactionSource = interactionSource,
				indication = null,
				onClick = onClick,
				onLongClick = onLongClick,
			)
	) {
		content()
		// Drawn last, so it's over the picture
		if (focused) Box(
			modifier = Modifier
				.matchParentSize()
				.border(2.dp, Color.White, shape)
		)
	}
}

/** What the "See all" card at the end of a list's shelf shows. */
@Composable
fun SeeAllCard(text: String) = Column(
	horizontalAlignment = Alignment.CenterHorizontally,
	verticalArrangement = Arrangement.spacedBy(10.dp, Alignment.CenterVertically),
	modifier = Modifier
		.fillMaxSize()
		.padding(Tokens.Space.spaceXs),
) {
	Icon(
		imageVector = ImageVector.vectorResource(R.drawable.ic_grid),
		contentDescription = null,
		tint = JellyfinTheme.colorScheme.listHeadline,
		modifier = Modifier.size(32.dp),
	)
	Text(
		text = text,
		color = JellyfinTheme.colorScheme.listHeadline,
		fontSize = 14.sp,
		fontWeight = FontWeight.W600,
		textAlign = TextAlign.Center,
		maxLines = 2,
	)
}
