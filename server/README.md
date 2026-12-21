# Pickyfin Server

Personal "Recommended for you" rows for every Jellyfin user. Runs as its own Docker
container next to Jellyfin and talks to it only through Jellyfin's web API: no
Jellyfin plugin, so Jellyfin updates can't break it.

## What it does

For each user it writes up to three private playlists:

- **Recommended for you**
- **Because You Watched …** (up to two, from the user's latest watches)

The [Pickyfin TV app](../.github/README.md) shows them as rows on the home screen.
Every other Jellyfin app shows them as normal playlists. Without this container,
there are no playlists, so no rows; everything else in Pickyfin works as usual.

It also writes each switched-on user a private Jellyfin entry (a display preference,
id `pickyfin`) that only the TV app reads: every title's **related titles**, for
"More like this", and its **Letterboxd and Rotten Tomatoes scores**. Related titles
use the same score as the admin page (tags and meaning), with the other parts of a
film series first. Titles the user's description rules out are left out, unless
they're looking at one of those. Because the TV gets all this from Jellyfin, it works
outside the home network too, through the same domain and access header; Pickyfin
Server itself never needs to be reachable from outside. The related titles are worked
out again when the library, tags or vectors changed (at most every 3 hours) and at
least daily: about 20 seconds for 2,000 titles.

The same entry carries each person's **shelves** for the TV's library pages, and the
Letterboxd lists each title is on. Shelves are made from the tags (narrow kinds alone,
broad ones split by mood and decade), moods, occasions, how a title feels, where and
when it's set, countries, what it's based on, acclaim, decades and directors; from
Letterboxd lists (read once a day from a [letterboxd-lists](https://github.com/Sternpaul/letterboxd-lists)
service: official and famous lists, in their order, once 12 or more of a list's films
are in the library and unwatched, well-known and nearly complete ones more often than
obscure ones, and ones that fit the person: their description, the countries they watch most,
their audio language in Jellyfin and the country the server is set to); from the time of year (Advent and Christmas,
Silvester, Karneval, Valentine's, Easter, Halloween, award season, Berlinale, Cannes,
Venice, TIFF, the seasons, and your own); and "Popular this week" (Letterboxd) or
"Series trending this week" (TMDB, with a TMDB key). The **Shelves** page switches kinds of
shelves, moments, list sections and single lists on or off for everyone. Each
person's **Shelves** tab shows a visit as their TV could show it, and lets you pin
shelves, hide shelves (or whole kinds), switch on lists that are off for everyone,
and make shelves of hand-picked titles for them.

How the picks are made:

1. **The library is classified once** by an AI, with a fixed vocabulary (81
   subcategories like *Heist* or *Folk Horror*, 28 moods, themes, intensity), plus
   TMDB keywords if you add a TMDB key.
2. **You describe each person** in a few sentences on the admin page, e.g. *"Loves
   slow-burn Korean thrillers and heist movies, lately into 70s sci-fi. No
   musicals."* This is the main signal. It's translated into the same vocabulary.
3. **You decide which watch history counts**: all of it, or only from a date on.
   Useful for shared TVs, where old history mixes several people.
4. **A shortlist** (around 150 unwatched movies the user may see) is scored against
   the description, the counted history and ratings, without AI.
5. **One AI call per user** picks the "Recommended for you" row from that
   shortlist. "Because You Watched" rows come from similarity to the seed movie.

**Letterboxd** (optional, per person): their public diary via the username
(read twice a day), and the full Letterboxd export (ZIP upload: all ratings,
watched films and the watchlist). Films they've
watched there are never recommended, good ratings shape their taste, films close
to ones they disliked move down, and watchlist films move up.

**Series** go through the same steps as films (described with the same tags plus
kinds of TV films don't have, like *Sitcom* or *Police Procedural*; TMDB, OMDb, web
lookup, matching by meaning), always after the films, so a TV library never holds up
anyone's picks. They have their own page in the admin's top bar.

- **Rows of their own** (Tuning, on by default): "Series for you" and "Because You
  Watched" a series, from series the person hasn't started. They're made the same way
  as the film rows and shown on each person's page; the TV app doesn't show them yet
  (a series can't go into a Jellyfin playlist: it turns into its episodes).
- **Taste both ways**: 3 or more episodes count, a finished series (most of its
  episodes, or 3+ seasons) counts most; series tried for an episode or two, and reality,
  talk and game shows, don't count. *How much series count for films* and *How much
  films count for series* are on the Tuning page; each person's page lists their series
  and what counts.
- Films and series have separate meaning matrices, so series never shift how films
  compare; the Matrix page shows films, series or both.

**Tuning page**: six plain settings for everyone: description or watch history,
safe picks or discoveries, variety, new arrivals, how much rows change between
refreshes, and skipping weakly rated films; plus the number and size of rows.

**Movies page**: browse everything the AI tagged, filter by tag or library, and
correct tags by hand. Movies you edit are never re-tagged by the AI.

Picks are refreshed daily, soon after the user finishes a movie, and when you
change their description. Each refresh is one AI call per user; classifying a new
movie costs a share of one call per 20 movies.

## Checking the AI's work

Tags can be wrong, especially for lesser-known films. Every film goes through three steps, and the Status page shows how far each one is, what it's doing and which model it uses:

1. **Describe.** An AI describes the film from what it knows, with every fact Jellyfin and TMDB have (genres, original title, countries, director, cast, keywords, plot). It also says whether it knows the film ("yes", "partly" or "no"). A genre check flags subcategories that fit none of Jellyfin's genres (a "Slasher" with only Crime and Drama).
2. **Check** (off by default). A second model reviews the tags, 40 films per call, and names only what looks wrong.
3. **Look up.** Web search engines find real text about the film, and an AI describes it again from everything together: the web text, the first description, what the second opinion said, Jellyfin's genres and TMDB's keywords. Engines: [Parallel](https://parallel.ai/mcp) (free without a key), [Exa](https://exa.ai), [Linkup](https://linkup.so), [Tavily](https://tavily.com) and Wikipedia (free, can be added to every lookup). They're tried in an order you set; each has its own allowance per day or month and its own dollar limit, and when one fails, finds nothing or has used its allowance, the next takes over. Flagged films can be looked up right away; "Look up the whole library" works through every film a few at a time, after the second opinion has checked it.

With OpenRouter, each step has a model order: tried from the top, three tries per model, then the next. By default steps 1 and 2 follow the most used free models on OpenRouter this week, and step 3 uses the same order as step 1. Any order can be changed on the AI page.

Besides subcategories, moods and themes, each film gets facts the web text makes reliable: critics' and audience scores (Rotten Tomatoes, Metacritic, IMDb) instead of the AI's guess, content notes (gore, animal harm, …) that a description like "nothing too gory" can rule out, what it's based on (a novel, a true story, …) and when and where it's set. They're used in picks and in "Because You Watched". When the tag set changes, films are described again by themselves, a few at a time.

What looks wrong goes to the **Issues** page.

Every movie shows how far its tags can be trusted: checked by you, looked up on the web, second opinion agrees, or AI only. The Movies page can filter by that, and any movie can be marked as checked.

On the Issues page, each movie can be opened and fixed by hand, looked up on the web, or marked as fine. When the second opinion disagrees, you pick a side: keep the current tags, use its suggestion, or just remove the tag it called wrong; the page shows the resulting tags for each. A movie already described from web text isn't offered another lookup for that, since the two AIs would only disagree again. Any movie can be looked up by hand from its page under Movies ("Look up on the web, then describe"). Movies you edit, decide on or mark as fine are never flagged again.

## Run it

```yaml
services:
  pickyfin-server:
    image: ghcr.io/sternpaul/pickyfin-server:latest
    restart: unless-stopped
    ports:
      - "8097:8097"
    environment:
      JELLYFIN_URL: http://jellyfin:8096   # how the container reaches Jellyfin
      JELLYFIN_API_KEY: "..."              # Jellyfin: Dashboard → API Keys → +
      TZ: Europe/Berlin   # log times in your time zone
    volumes:
      - ./pickyfin-data:/data
```

### With Portainer

**Easiest: add it to the stack Jellyfin is in**, so it can reach Jellyfin by its
service name.

1. Portainer → *Stacks* → your Jellyfin stack → *Editor*.
2. Add this under `services:` (same indentation as the Jellyfin service). Replace
   `jellyfin` in `JELLYFIN_URL` with the name of the Jellyfin service in that
   file, if it's different, and paste your API key:

   ```yaml
     pickyfin-server:
       image: ghcr.io/sternpaul/pickyfin-server:latest
       restart: unless-stopped
       ports:
         - "8097:8097"
       environment:
         JELLYFIN_URL: http://jellyfin:8096
         JELLYFIN_API_KEY: "..."
         TZ: Europe/Berlin   # log times in your time zone
       volumes:
         - pickyfin-data:/data
   ```

3. At the bottom of the file add (or extend an existing `volumes:` section):

   ```yaml
   volumes:
     pickyfin-data:
   ```

4. *Update the stack*. Jellyfin isn't restarted unless its own part changed.

**Or as its own stack:** same service, but `JELLYFIN_URL` then has to be an
address the container can reach, e.g. `http://<home server IP>:8096`.

**Updating later:** Stack → *Update the stack* with *Re-pull image* switched on.

### Letterboxd ratings and reviews (optional)

Pickyfin can show each film's Letterboxd rating and most-liked reviews, count the
rating in the picks (more than any other score) and use the reviews when it
matches films by meaning. It reads them from
[letterboxd-collector](https://github.com/Sternpaul/letterboxd-collector), a
separate small service; Pickyfin itself never contacts Letterboxd.

Add it, with FlareSolverr (needed for the reviews), to the same stack:

```yaml
  letterboxd-collector:
    image: ghcr.io/sternpaul/letterboxd-collector:latest
    container_name: letterboxd-collector
    restart: unless-stopped
    environment:
      JELLYFIN_URL: http://jellyfin:8096
      JELLYFIN_API_KEY: "..."   # its own key: Dashboard → API Keys → +
      LBXD_FLARESOLVERR_URL: http://flaresolverr:8191/v1
    volumes:
      - ./letterboxd-data:/data
  flaresolverr:
    image: ghcr.io/flaresolverr/flaresolverr:latest
    container_name: flaresolverr
    restart: unless-stopped
```

In the same stack Pickyfin finds it on its own at
`http://letterboxd-collector:8098`. Running it somewhere else, or with
`API_TOKEN` set? Enter its address and token on the **AI** page under
*Letterboxd*; *Check connection* shows whether it's reached and how many films it
has rated. The first collection takes about 10 seconds per film; Pickyfin reads
new ratings every 6 hours (changeable there). The Pickyfin TV app reads the ratings
from the user's Pickyfin entry in Jellyfin (see above) and shows the Letterboxd
rating on a film's details screen. For a user without an entry (switched off) it
asks Pickyfin Server directly, at Jellyfin's address on port 8097, or the address
under *Settings → Pickyfin Server*. See the collector's README for all its options.

Then open `http://<server>:8097` and sign in with a Jellyfin administrator account:

1. **AI**: choose a provider (OpenRouter, Google AI, OpenAI or Anthropic) and enter
   its key, or click *Take over settings* if the AI Movie Recommender plugin is
   installed. *Test connection* checks it.
2. **Libraries**: switch off libraries that should never be recommended from.
   Their movies aren't sent to the AI either.
3. **Users**: everyone starts switched off. Turn on the people who should get
   recommendations and write a line or two about each.

The first start tags every movie once, which takes a while for a big library
(20 movies per AI call); the Status page shows the progress.

Keep port 8097 on your home network; the admin page doesn't need to be public.

## Moving from the AI Movie Recommender plugin

The plugin's "For You" playlists would show up next to these rows. Turn the
plugin's playlists off (or uninstall it) once Pickyfin Server has made its first
picks.

## Development

```bash
cd server/src
JELLYFIN_URL=http://localhost:8096 JELLYFIN_API_KEY=... PICKYFIN_DATA=./data dotnet run
```

The AI providers, the classification vocabulary, the classifier and TMDB
enrichment come from the AI Movie Recommender plugin.
