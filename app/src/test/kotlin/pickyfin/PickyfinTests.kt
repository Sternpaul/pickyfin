package org.jellyfin.androidtv.pickyfin

import io.kotest.core.spec.style.FunSpec
import io.kotest.matchers.shouldBe

class PickyfinTests : FunSpec({
	test("AccessHeaderStore.hostOf() finds the host in whatever was typed") {
		AccessHeaderStore.hostOf("media.example.com") shouldBe "media.example.com"
		AccessHeaderStore.hostOf("https://Media.Example.com") shouldBe "media.example.com"
		AccessHeaderStore.hostOf("https://media.example.com:8920/jellyfin") shouldBe "media.example.com"
		AccessHeaderStore.hostOf("http://192.168.1.5:8096") shouldBe "192.168.1.5"
		AccessHeaderStore.hostOf("[fd00::1]:8096") shouldBe "[fd00::1]"
		AccessHeaderStore.hostOf("  ") shouldBe null
	}

	test("PickyfinServerStore finds Pickyfin Server next to Jellyfin, and reads typed addresses") {
		PickyfinServerStore.automatic("http://192.168.1.5:8096") shouldBe "http://192.168.1.5:8097"
		PickyfinServerStore.automatic("https://media.example.com/jellyfin") shouldBe "https://media.example.com:8097"
		PickyfinServerStore.automatic("http://[fd00::1]:8096") shouldBe "http://[fd00::1]:8097"
		PickyfinServerStore.automatic(null) shouldBe null
		PickyfinServerStore.normalize("192.168.1.20:8097/") shouldBe "http://192.168.1.20:8097"
		PickyfinServerStore.normalize("https://picky.example.com") shouldBe "https://picky.example.com"
		PickyfinServerStore.normalize("  ") shouldBe ""
	}

	test("PickyfinScores.parse() reads the server's ratings list") {
		val films = PickyfinScores.parse(
			"""{"Hours":6,"Films":[{"I":"0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0","L":4.4,"R":91},{"I":"11111111-2222-3333-4444-555555555555","L":null,"R":60},{"I":"bad","L":3.0}],"New":1}"""
		)
		films.size shouldBe 2
		films[java.util.UUID.fromString("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")] shouldBe PickyfinScores.Scores(4.4, 91)
		films[java.util.UUID.fromString("11111111-2222-3333-4444-555555555555")] shouldBe PickyfinScores.Scores(null, 60)
	}

	test("PickyfinData.parse() reads the entry Pickyfin Server writes into Jellyfin") {
		val a = java.util.UUID.fromString("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")
		val b = java.util.UUID.fromString("11111111-2222-3333-4444-555555555555")
		val c = java.util.UUID.fromString("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")
		val user = java.util.UUID.randomUUID()
		val ids = listOf(a, b, c).joinToString("") { it.toString().replace("-", "") }
		val entry = PickyfinData.parse(user, 5L, mapOf("v" to "1", "ids" to ids, "related" to "2,1;;0,9", "lb" to "41,,", "rt" to "88,,57", "hours" to "6", "skipForwardLength" to "30000"))!!
		entry.related(a) shouldBe listOf(c, b)
		entry.related(b) shouldBe null              // nothing for it: Jellyfin's own
		entry.related(c) shouldBe listOf(a)         // a number outside the list is skipped
		entry.related(java.util.UUID.randomUUID()) shouldBe null
		entry.ratings shouldBe mapOf(a to PickyfinScores.Scores(4.1, 88), c to PickyfinScores.Scores(null, 57))
		entry.user shouldBe user

		PickyfinData.parse(user, 5L, mapOf("v" to "2", "ids" to ids)) shouldBe null          // a newer format
		PickyfinData.parse(user, 5L, mapOf("skipForwardLength" to "30000")) shouldBe null    // nothing written by Pickyfin
		PickyfinData.parse(user, 5L, mapOf("v" to "1", "ids" to "abc")) shouldBe null
	}

	test("listGroups() puts started lists first and counts only this library's titles") {
		val here = java.util.UUID(0, 1)
		val there = java.util.UUID(0, 2)
		val ids = (1L..6L).map { java.util.UUID(1, it) }
		fun list(key: String, section: String, items: List<java.util.UUID>, progress: String) =
			Shelf(key, key, section, 1.0, items, progress = progress, all = items)
		val set = ShelfSet(
			emptyList(), emptyList(), emptyList(), emptyList(),
			libraries = ids.associateWith { setOf(if (it == ids[5]) there else here) },
			lists = listOf(
				list("little", "Official", ids.take(4), "1/4"),
				list("nearly", "", ids.take(4), "3/4"),
				list("done", "Official", ids.take(2), "2/2"),
				list("split", "Official", ids, "3/6"),
				list("elsewhere", "Official", ids.takeLast(1), "0/1"),
			),
		)
		val groups = listGroups(set, here, "Started", "Lists")
		groups.map { it.title to it.lists.map { l -> l.shelf.key } } shouldBe listOf(
			"Started" to listOf("nearly", "little"),
			"Official" to listOf("little", "done", "split"),
			"Lists" to listOf("nearly"),
		)
		val split = groups[1].lists.last()
		split.count shouldBe 5
		split.seen shouldBe null
	}

	test("PickyfinData.parse() reads the shelves and the lists each title is on") {
		val a = java.util.UUID.fromString("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")
		val b = java.util.UUID.fromString("11111111-2222-3333-4444-555555555555")
		val hex = { u: java.util.UUID -> u.toString().replace("-", "") }
		val shelves = """{"ids":"${hex(b)}${hex(a)}","pinned":["moment:christmas"],"constant":["popular"],"personal":[],
			"shelves":[{"k":"popular","t":"Popular this week","f":"popular","w":1,"i":[1,0],"u":1},
			{"k":"moment:christmas","t":"Christmas","f":"moment","w":9,"i":[0],"o":"d"},
			{"k":"continue:x.json","t":"Continue: X","f":"continue","w":1.5,"i":[1],"p":"8/20","a":[0,1]}],
			"lists":[{"k":"list:x.json","t":"X","s":"Official","p":"1/2","a":[1,0]},{"k":"continue:x.json","t":"Y","s":"Official","p":"8/20"}],
			"libs":["0a1b2c3d4e5f60718293a4b5c6d7e8f9"],"lib":";0"}"""
		val entry = PickyfinData.parse(java.util.UUID.randomUUID(), 5L, mapOf("v" to "1", "ids" to hex(a) + hex(b),
			"shelves.movie" to shelves, "lists" to "Top 100 German Films\nThe Criterion Collection", "onlists" to "0.12,1.0;"))!!
		val set = entry.shelves.getValue(PickyfinShelves.MOVIES)
		set.find("popular")!!.items shouldBe listOf(a, b)
		set.find("popular")!!.keepWatched shouldBe true
		set.find("moment:christmas")!!.time shouldBe "d"
		set.find("continue:x.json")!!.progress shouldBe "8/20"
		set.pinned shouldBe listOf("moment:christmas")
		// b is in no library the server knows (shown everywhere), a only in its own
		val library = java.util.UUID.fromString("0a1b2c3d-4e5f-6071-8293-a4b5c6d7e8f9")
		set.inLibrary(set.find("popular")!!, library) shouldBe listOf(a, b)
		set.inLibrary(set.find("popular")!!, java.util.UUID.randomUUID()) shouldBe listOf(b)
		// The Lists page and "See all"
		set.lists.first().run { title shouldBe "X"; family shouldBe "Official"; all shouldBe listOf(a, b); progress shouldBe "1/2" }
		set.findList("list:x.json")!!.all shouldBe listOf(a, b)
		set.lists[1].all shouldBe listOf(b, a)   // order taken from its shelf
		entry.shelves.containsKey(PickyfinShelves.SERIES) shouldBe false
		entry.lists(a) shouldBe listOf("Top 100 German Films" to 12, "The Criterion Collection" to 0)
		entry.lists(b) shouldBe emptyList()
		PickyfinShelves.parse("not json") shouldBe null
	}

	test("PickyfinShelves.visit() picks 10 to 14, pinned first, few lists, families apart") {
		fun shelf(key: String, family: String, weight: Double = 1.0) = Shelf(key, key, family, weight, listOf(java.util.UUID.randomUUID()))
		val pool = buildList {
			add(shelf("moment:christmas", "moment")); add(shelf("popular", "popular")); add(shelf("continue:a", "continue"))
			repeat(10) { add(shelf("list:$it", "lists", 5.0)) }
			repeat(6) { add(shelf("kind:$it", "kind")) }
			repeat(6) { add(shelf("mood:$it", "mood")) }
			repeat(6) { add(shelf("place:$it", "place")) }
			repeat(6) { add(shelf("decade:$it", "decade")) }
			add(Shelf("empty", "empty", "kind", 100.0, emptyList()))
		}
		val set = ShelfSet(pool, listOf("moment:christmas"), listOf("popular"), listOf("continue:a"))
		repeat(40) { seed ->
			val visit = PickyfinShelves.visit(set, kotlin.random.Random(seed), hour = 20, recent = setOf("list:0"))
			(visit.size in 10..14) shouldBe true
			visit.take(3).map { it.key } shouldBe listOf("moment:christmas", "popular", "continue:a")
			(visit.count { it.family == "lists" } <= 3) shouldBe true
			visit.groupBy { it.family }.all { (family, list) -> family == "lists" || list.size <= 2 } shouldBe true
			visit.any { it.key == "empty" } shouldBe false
			visit.map { it.key }.distinct().size shouldBe visit.size
			visit.zipWithNext().all { (x, y) -> x.family != y.family } shouldBe true
		}
	}

	test("Updater.versionCodeOf() matches the build's version codes") {
		Updater.versionCodeOf("0.19.10-pickyfin.1") shouldBe 191001
		Updater.versionCodeOf("0.19.10-pickyfin.12") shouldBe 191012
		Updater.versionCodeOf("0.20.0-pickyfin.1") shouldBe 200001
		Updater.versionCodeOf("0.19.10") shouldBe 191099
		Updater.versionCodeOf("not a version") shouldBe 0
	}
})
