package org.jellyfin.androidtv.pickyfin

import android.content.Context
import androidx.leanback.widget.HeaderItem
import androidx.leanback.widget.ListRow
import androidx.leanback.widget.Presenter
import androidx.leanback.widget.Row
import androidx.lifecycle.ProcessLifecycleOwner
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.int
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.jellyfin.androidtv.data.repository.ItemRepository
import org.jellyfin.androidtv.ui.itemhandling.BaseItemDtoBaseRowItem
import org.jellyfin.androidtv.ui.itemhandling.ItemRowAdapter
import org.jellyfin.androidtv.ui.itemhandling.setItems
import org.jellyfin.androidtv.ui.presentation.MutableObjectAdapter
import org.jellyfin.sdk.api.client.ApiClient
import org.jellyfin.sdk.api.client.extensions.itemsApi
import org.jellyfin.sdk.model.api.BaseItemDto
import org.jellyfin.sdk.model.api.request.GetItemsRequest
import org.jellyfin.sdk.model.serializer.toUUID
import org.koin.core.context.GlobalContext
import timber.log.Timber
import java.util.UUID
import kotlin.random.Random

/** A shelf on a library page, as Pickyfin Server made it (see its Shelves.cs). */
data class Shelf(
	val key: String,
	val title: String,
	val family: String,
	val weight: Double,
	val items: List<UUID>,
	/** "d": suits the day better; "n": late evenings. */
	val time: String? = null,
	/** Watched titles stay in (Popular this week is Letterboxd's order as it is). */
	val keepWatched: Boolean = false,
	/** "Continue …": how far they are, e.g. "12/30". */
	val progress: String? = null,
	/** A Letterboxd list's whole order in the library, watched ones too ("See all"). */
	val all: List<UUID> = emptyList(),
)

/** The last card of a list's shelf: opens the whole list ([PickyfinListFragment]). */
class SeeAllButton(val shelf: Shelf, val library: UUID?, text: String) :
	org.jellyfin.androidtv.ui.GridButton(PickyfinShelves.SEE_ALL, text, org.jellyfin.androidtv.R.drawable.ic_grid)

/** One kind's shelves (films or series) for the signed-in user. */
class ShelfSet(
	val shelves: List<Shelf>,
	val pinned: List<String>,
	val constant: List<String>,
	val personal: List<String>,
	/** The libraries each title is in; a title missing here is shown everywhere. */
	val libraries: Map<UUID, Set<UUID>> = emptyMap(),
	/** Every Letterboxd list in the library, for the Lists page (family = its section). */
	val lists: List<Shelf> = emptyList(),
) {
	private val byKey = shelves.associateBy { it.key }
	fun find(key: String): Shelf? = byKey[key]
	/** A list by key: its shelf, or else its Lists page entry. */
	fun findList(key: String): Shelf? = byKey[key]?.takeIf { it.all.isNotEmpty() } ?: lists.firstOrNull { it.key == key }

	/** The shelf's titles that are in this library (all of them without a library). */
	fun inLibrary(shelf: Shelf, library: UUID?): List<UUID> =
		if (library == null) shelf.items else shelf.items.filter { libraries[it]?.contains(library) != false }
}

/**
 * The shelves on the Movies and Shows library pages: Pickyfin Server builds them from the tags,
 * Letterboxd lists and the time of year, and writes them into Jellyfin with the rest of the
 * Pickyfin data. The TV picks 10 to 14 of them on every visit ([visit]) and remembers the last
 * visits, so the page is different each time.
 */
object PickyfinShelves {
	const val MOVIES = "movie"
	const val SERIES = "series"
	/** GridButton id of "See all" (any other screen ignores it). */
	const val SEE_ALL = 9301
	/** GridButton id of "Lists" on the library page. */
	const val LISTS = 9302
	private const val PREFS = "pickyfin_shelves"
	private const val REMEMBERED_VISITS = 3
	/** Titles asked from Jellyfin at once (the ids go in the address). */
	private const val CHUNK = 40

	private val json = Json { ignoreUnknownKeys = true }

	/** The signed-in user's shelves of a kind, if Pickyfin Server wrote some. */
	@JvmStatic
	fun current(kind: String): ShelfSet? {
		val data = GlobalContext.getOrNull()?.getOrNull<PickyfinData>() ?: return null
		return data.current()?.shelves?.get(kind)?.takeIf { it.shelves.isNotEmpty() }
	}

	/** Parses "shelves.movie" or "shelves.series" from the entry; null when missing or unreadable. */
	fun parse(text: String?): ShelfSet? {
		if (text.isNullOrBlank()) return null
		return try {
			val root = json.parseToJsonElement(text).jsonObject
			val packed = root["ids"]?.jsonPrimitive?.contentOrNull.orEmpty()
			if (packed.length % 32 != 0) return null
			val ids = Array(packed.length / 32) { packed.substring(it * 32, it * 32 + 32).toUUID() }
			fun keys(name: String) = (root[name] as? JsonArray)?.mapNotNull { it.jsonPrimitive.contentOrNull }.orEmpty()
			val shelves = (root["shelves"] as? JsonArray).orEmpty().mapNotNull { element ->
				val s = element as? JsonObject ?: return@mapNotNull null
				val key = s["k"]?.jsonPrimitive?.contentOrNull ?: return@mapNotNull null
				Shelf(
					key = key,
					title = s["t"]?.jsonPrimitive?.contentOrNull.orEmpty(),
					family = s["f"]?.jsonPrimitive?.contentOrNull.orEmpty(),
					weight = s["w"]?.jsonPrimitive?.doubleOrNull ?: 1.0,
					items = s["i"]?.jsonArray?.mapNotNull { ids.getOrNull(it.jsonPrimitive.int) }.orEmpty(),
					time = s["o"]?.jsonPrimitive?.contentOrNull,
					keepWatched = s["u"]?.jsonPrimitive?.intOrNull == 1,
					progress = s["p"]?.jsonPrimitive?.contentOrNull,
					all = (s["a"] as? JsonArray)?.mapNotNull { ids.getOrNull(it.jsonPrimitive.int) }.orEmpty(),
				)
			}
			val libs = (root["libs"] as? JsonArray)?.mapNotNull { it.jsonPrimitive.contentOrNull?.takeIf { l -> l.length == 32 }?.toUUID() }.orEmpty()
			val perTitle = root["lib"]?.jsonPrimitive?.contentOrNull?.split(';').orEmpty()
			val libraries = ids.withIndex().mapNotNull { (i, id) ->
				val of = perTitle.getOrNull(i)?.split(',')?.mapNotNull { it.toIntOrNull()?.let(libs::getOrNull) }?.toSet()
				if (of.isNullOrEmpty()) null else id to of
			}.toMap()
			val lists = (root["lists"] as? JsonArray).orEmpty().mapNotNull { element ->
				val s = element as? JsonObject ?: return@mapNotNull null
				val key = s["k"]?.jsonPrimitive?.contentOrNull ?: return@mapNotNull null
				// Left out when the list is a shelf too: its order is there
				val all = (s["a"] as? JsonArray)?.mapNotNull { ids.getOrNull(it.jsonPrimitive.int) }
					?: shelves.firstOrNull { it.key == key }?.all.orEmpty()
				Shelf(
					key = key,
					title = s["t"]?.jsonPrimitive?.contentOrNull.orEmpty(),
					family = s["s"]?.jsonPrimitive?.contentOrNull.orEmpty(),
					weight = 1.0,
					items = all,
					progress = s["p"]?.jsonPrimitive?.contentOrNull,
					all = all,
				)
			}
			ShelfSet(shelves, keys("pinned"), keys("constant"), keys("personal"), libraries, lists)
		} catch (error: Exception) {
			Timber.w(error, "Pickyfin: shelves unreadable")
			null
		}
	}

	/**
	 * One visit, as Pickyfin Server's Shelves.Visit picks it: the pinned shelves, the constant
	 * ones, two personal ones, then shelves drawn by weight until there are 10 to 14. Lately
	 * shown ones come up less, at most 3 Letterboxd lists and 2 of any other family, late
	 * evenings favour darker shelves and daytime lighter ones, and families don't follow each other.
	 */
	fun visit(set: ShelfSet, random: Random, hour: Int, recent: Set<String> = emptySet()): List<Shelf> {
		val chosen = mutableListOf<Shelf>()
		val target = random.nextInt(10, 15)
		fun take(shelf: Shelf?) {
			if (shelf != null && shelf.items.isNotEmpty() && shelf !in chosen) chosen.add(shelf)
		}
		set.pinned.forEach { take(set.find(it)) }
		set.constant.forEach { take(set.find(it)) }

		fun weight(s: Shelf): Double {
			var w = s.weight * if (s.key in recent) 0.25 else 1.0
			val night = hour >= 21 || hour < 4
			val day = hour in 7..17
			if (s.time == "n") w *= if (night) 1.5 else if (day) 0.7 else 1.0
			if (s.time == "d") w *= if (day) 1.3 else if (night) 0.7 else 1.0
			return w
		}
		fun draw(from: List<Shelf>): Shelf? {
			val list = from.filter { it.items.isNotEmpty() && it !in chosen }
			val total = list.sumOf(::weight)
			if (total <= 0) return null
			var r = random.nextDouble() * total
			for (s in list) {
				r -= weight(s)
				if (r <= 0) return s
			}
			return list.last()
		}
		val personal = set.personal.mapNotNull(set::find)
		repeat(2) { take(draw(personal)) }
		val head = chosen.size

		fun fits(s: Shelf) = chosen.count { it.family == s.family } < if (s.family == "lists") 3 else 2
		while (chosen.size < target) take(draw(set.shelves.filter(::fits)) ?: break)

		val rest = chosen.drop(head).toMutableList()
		val ordered = chosen.take(head).toMutableList()
		while (rest.isNotEmpty()) {
			val last = ordered.lastOrNull()?.family
			// The family with the most left goes first, so none is left to sit next to itself
			val pick = rest.filter { it.family != last }.maxByOrNull { s -> rest.count { it.family == s.family } } ?: rest.first()
			ordered.add(pick)
			rest.remove(pick)
		}
		return ordered
	}

	/** Shelves shown on the last few visits of this user and kind, on this TV. */
	fun recent(context: Context, user: UUID, kind: String): Set<String> =
		context.getSharedPreferences(PREFS, Context.MODE_PRIVATE).getString("$user.$kind", null)
			?.split('\n')?.flatMap { it.split('\t') }?.filter { it.isNotEmpty() }?.toSet().orEmpty()

	fun remember(context: Context, user: UUID, kind: String, shown: List<Shelf>) {
		val prefs = context.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
		val visits = prefs.getString("$user.$kind", null)?.split('\n').orEmpty()
		val kept = (listOf(shown.joinToString("\t") { it.key }) + visits).take(REMEMBERED_VISITS)
		prefs.edit().putString("$user.$kind", kept.joinToString("\n")).apply()
	}

	/**
	 * Adds a row for the shelf now (so rows stay in their order) and fills it when Jellyfin
	 * answered: only titles this user may see come back; watched ones are left out unless the
	 * shelf keeps them; Pickyfin's order. A row that ends up empty goes again.
	 */
	@JvmStatic
	@JvmOverloads
	fun addRow(
		context: Context,
		api: ApiClient,
		rows: MutableObjectAdapter<Row>,
		presenter: Presenter,
		set: ShelfSet,
		shelf: Shelf,
		title: String = shelf.title,
		parentId: UUID? = null,
		index: Int = rows.size(),
	): ListRow {
		val adapter = ItemRowAdapter(context, ArrayList<BaseItemDto>(), presenter, rows, true)
		val header = HeaderItem(if (shelf.progress != null) "$title  ·  ${shelf.progress}" else title)
		val row = ListRow(header, adapter)
		adapter.setRow(row)
		rows.add(index.coerceIn(0, rows.size()), row)
		ProcessLifecycleOwner.get().lifecycleScope.launch {
			val items = try {
				load(api, shelf, set.inLibrary(shelf, parentId))
			} catch (error: Exception) {
				Timber.w(error, "Pickyfin: shelf ${shelf.key} not loaded")
				emptyList()
			}
			if (items.isEmpty()) rows.remove(row)
			else {
				adapter.setItems(items = items, transform = { item, _ -> BaseItemDtoBaseRowItem(item) })
				// A list: its last card opens the whole list
				val whole = set.inLibrary(shelf.copy(items = shelf.all), parentId)
				if (whole.isNotEmpty()) adapter.add(
					org.jellyfin.androidtv.ui.itemhandling.GridButtonBaseRowItem(
						SeeAllButton(shelf, parentId, context.getString(org.jellyfin.androidtv.R.string.pickyfin_see_all, whole.size))
					)
				)
			}
		}
		return row
	}

	/** The shelf's titles from Jellyfin, in the shelf's order ([ids]: the ones of the shelf to show). */
	suspend fun load(api: ApiClient, shelf: Shelf, ids: List<UUID> = shelf.items): List<BaseItemDto> = withContext(Dispatchers.IO) {
		val found = ids.chunked(CHUNK).flatMap { chunk ->
			api.itemsApi.getItems(
				GetItemsRequest(
					ids = chunk,
					fields = ItemRepository.browseFields,
					imageTypeLimit = 1,
					enableUserData = true,
					enableTotalRecordCount = false,
				)
			).content.items
		}
		val place = ids.withIndex().associate { it.value to it.index }
		found.distinctBy { it.id }
			.filter { shelf.keepWatched || it.userData?.played != true }
			.sortedBy { place[it.id] ?: Int.MAX_VALUE }
	}
}
