package org.jellyfin.androidtv.pickyfin

import android.content.Context
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import org.jellyfin.androidtv.auth.repository.UserRepository
import org.jellyfin.sdk.api.client.ApiClient
import org.jellyfin.sdk.api.client.extensions.displayPreferencesApi
import org.jellyfin.sdk.api.client.extensions.itemsApi
import org.jellyfin.sdk.model.api.BaseItemDto
import org.jellyfin.sdk.model.api.request.GetItemsRequest
import org.jellyfin.sdk.model.api.request.GetSimilarItemsRequest
import org.jellyfin.sdk.model.serializer.toUUID
import org.koin.core.context.GlobalContext
import timber.log.Timber
import java.io.File
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean

/**
 * What Pickyfin Server writes into Jellyfin for the signed-in user: every title's related
 * titles and its scores, in a private display-preferences entry (id and client "pickyfin").
 *
 * It comes from Jellyfin like everything else, so it works wherever Jellyfin does, also
 * outside the home network behind the access header; the app never needs to reach Pickyfin
 * Server for it. Read when the home screen loads (at most every hour) and kept on disk per
 * user, so it's there at once after a restart.
 *
 * No entry (no Pickyfin Server, an older one, or the user is switched off there): "More like
 * this" stays Jellyfin's own, and the scores are asked from Pickyfin Server directly as before.
 */
class PickyfinData(
	context: Context,
	private val api: ApiClient,
	private val users: UserRepository,
	private val scores: PickyfinScores,
) {
	/** One user's entry, read from Jellyfin at [readAt]. */
	class Entry(
		val user: UUID,
		private val ids: Array<UUID>,
		private val related: Array<IntArray>,
		val ratings: Map<UUID, PickyfinScores.Scores>,
		val readAt: Long,
		/** The library pages' shelves by kind ([PickyfinShelves.MOVIES], [PickyfinShelves.SERIES]). */
		val shelves: Map<String, ShelfSet> = emptyMap(),
		private val listNames: List<String> = emptyList(),
		private val onLists: List<String> = emptyList(),
	) {
		private val index: Map<UUID, Int> = HashMap<UUID, Int>(ids.size * 2).apply { ids.forEachIndexed { i, id -> put(id, i) } }

		/** The item's related titles, best first; null when Pickyfin has none for it. */
		fun related(item: UUID): List<UUID>? {
			val list = related.getOrNull(index[item] ?: return null) ?: return null
			return list.asList().mapNotNull { ids.getOrNull(it) }.ifEmpty { null }
		}

		/** The Letterboxd lists the item is on, best place first: name and place (0: not a ranked list). */
		fun lists(item: UUID): List<Pair<String, Int>> {
			val text = onLists.getOrNull(index[item] ?: return emptyList()) ?: return emptyList()
			if (text.isEmpty()) return emptyList()
			return text.split(',').mapNotNull { pair ->
				val list = pair.substringBefore('.').toIntOrNull() ?: return@mapNotNull null
				val name = listNames.getOrNull(list) ?: return@mapNotNull null
				name to (pair.substringAfter('.', "0").toIntOrNull() ?: 0)
			}
		}
	}

	private val dir = File(context.filesDir, "pickyfin_data")
	private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
	private val loading = AtomicBoolean(false)
	@Volatile private var entry: Entry? = null
	@Volatile private var failedAt = 0L

	/** The signed-in user's entry, if it's loaded. */
	fun current(): Entry? {
		val user = users.currentUser.value?.id ?: return null
		return entry?.takeIf { it.user == user }
	}

	/** Reads the entry from Jellyfin when it's older than an hour or belongs to someone else. */
	fun refreshIfDue() {
		val user = users.currentUser.value?.id ?: return
		val now = System.currentTimeMillis()
		val known = entry?.takeIf { it.user == user }
		if (known != null && now - known.readAt < REREAD_MS) return
		if (now - failedAt < RETRY_MS) {
			if (known == null) scores.refreshIfDue()
			return
		}
		if (!loading.compareAndSet(false, true)) return
		scope.launch {
			try {
				if (entry?.user != user) readFile(user)
				download(user)
			} finally {
				loading.set(false)
			}
		}
	}

	private suspend fun download(user: UUID) {
		val prefs = try {
			api.displayPreferencesApi.getDisplayPreferences(displayPreferencesId = PREFS_ID, client = PREFS_CLIENT).content.customPrefs
		} catch (error: Exception) {
			Timber.d(error, "Pickyfin: data not read from Jellyfin")
			failedAt = System.currentTimeMillis()
			if (current() == null) scores.refreshIfDue()
			return
		}
		failedAt = 0
		val saved = Saved(user.toString(), System.currentTimeMillis(), prefs.filterKeys { it in KEYS })
		val parsed = parse(saved)
		if (parsed == null) {
			// Nothing written for this user: forget an older copy and use the server directly for scores
			if (entry?.user == user) entry = null
			file(user).delete()
			scores.fromJellyfin(null)
			scores.refreshIfDue()
			return
		}
		use(parsed)
		try {
			dir.mkdirs()
			file(user).writeText(json.encodeToString(Saved.serializer(), saved))
		} catch (error: Exception) {
			Timber.d(error, "Pickyfin: data not kept on disk")
		}
	}

	private fun readFile(user: UUID) {
		try {
			val file = file(user)
			if (!file.exists()) return
			parse(json.decodeFromString(Saved.serializer(), file.readText()))?.let(::use)
		} catch (error: Exception) {
			Timber.d(error, "Pickyfin: saved data unreadable")
		}
	}

	private fun use(parsed: Entry) {
		entry = parsed
		scores.fromJellyfin(parsed.ratings)
	}

	private fun file(user: UUID) = File(dir, "$user.json")

	/** As kept on disk: the entry's keys as Jellyfin gave them, and when they were read. */
	@Serializable
	private data class Saved(val user: String, val at: Long, val prefs: Map<String, String?>)

	companion object {
		const val PREFS_ID = "pickyfin"
		const val PREFS_CLIENT = "pickyfin"
		private const val FORMAT = "1"
		private val KEYS = setOf("v", "at", "hours", "ids", "related", "lb", "rt", "shelves.movie", "shelves.series", "lists", "onlists")
		private const val REREAD_MS = 60 * 60 * 1000L
		private const val RETRY_MS = 10 * 60 * 1000L
		private val json = Json { ignoreUnknownKeys = true }

		private fun parse(saved: Saved): Entry? = parse(UUID.fromString(saved.user), saved.at, saved.prefs)

		/** See Pickyfin Server's TvData for the format. Null when there's no usable entry. */
		fun parse(user: UUID, at: Long, prefs: Map<String, String?>): Entry? = try {
			val packed = prefs["ids"].orEmpty()
			if (prefs["v"] != FORMAT || packed.isEmpty() || packed.length % 32 != 0) null else {
				val ids = Array(packed.length / 32) { packed.substring(it * 32, it * 32 + 32).toUUID() }
				val groups = prefs["related"].orEmpty().split(';')
				val related = Array(ids.size) { i ->
					groups.getOrNull(i)?.takeIf { it.isNotEmpty() }?.split(',')?.mapNotNull { it.toIntOrNull() }?.toIntArray() ?: IntArray(0)
				}
				val lb = prefs["lb"].orEmpty().split(',')
				val rt = prefs["rt"].orEmpty().split(',')
				val ratings = HashMap<UUID, PickyfinScores.Scores>()
				for (i in ids.indices) {
					val letterboxd = lb.getOrNull(i)?.toIntOrNull()?.let { it / 10.0 }?.takeIf { it > 0 && it <= 5 }
					val rottenTomatoes = rt.getOrNull(i)?.toIntOrNull()?.takeIf { it in 0..100 }
					if (letterboxd != null || rottenTomatoes != null) ratings[ids[i]] = PickyfinScores.Scores(letterboxd, rottenTomatoes)
				}
				val shelves = buildMap {
					PickyfinShelves.parse(prefs["shelves.movie"])?.let { put(PickyfinShelves.MOVIES, it) }
					PickyfinShelves.parse(prefs["shelves.series"])?.let { put(PickyfinShelves.SERIES, it) }
				}
				val listNames = prefs["lists"]?.takeIf { it.isNotEmpty() }?.split('\n').orEmpty()
				val onLists = prefs["onlists"]?.split(';').orEmpty()
				Entry(user, ids, related, ratings, at, shelves, listNames, onLists)
			}
		} catch (error: Exception) {
			Timber.w(error, "Pickyfin: data from Jellyfin unreadable")
			null
		}
	}
}

/**
 * "More like this" (and every other row of similar titles) from Pickyfin: the titles Pickyfin
 * Server found related, in its order, the ones already watched last. Null when Pickyfin has
 * nothing for the item, so the caller asks Jellyfin as before.
 */
object PickyfinRelated {
	@JvmStatic
	suspend fun load(api: ApiClient, query: GetSimilarItemsRequest): List<BaseItemDto>? {
		val data = GlobalContext.getOrNull()?.getOrNull<PickyfinData>() ?: return null
		val ids = data.current()?.related(query.itemId) ?: return null
		return try {
			// Only titles this user can see come back (library access, parental control)
			val items = api.itemsApi.getItems(
				GetItemsRequest(
					ids = ids,
					fields = query.fields,
					enableUserData = true,
					enableTotalRecordCount = false,
				)
			).content.items
			val place = ids.withIndex().associate { it.value to it.index }
			items.sortedWith(compareBy<BaseItemDto> { it.userData?.played == true }.thenBy { place[it.id] ?: Int.MAX_VALUE })
				.take(query.limit ?: ids.size)
				.ifEmpty { null }
		} catch (error: Exception) {
			Timber.w(error, "Pickyfin: related titles not loaded")
			null
		}
	}
}
