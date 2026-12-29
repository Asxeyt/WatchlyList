<div align="center">

<img src="wwwroot/images/favicon-180.png" width="96" alt="WatchlyList logo" />

# WatchlyList

**One place for everything you watch, read and play.**

Track movies, series, anime, manga, webtoons, books, games, comics and cartoons.<br>
Rate them, share your lists and talk about them with friends.

[![Version](https://img.shields.io/badge/version-3.0.0-e50914)](https://github.com/Asxeyt/WatchlyList/releases)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-16-4169E1?logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![Docker](https://img.shields.io/badge/Docker-ready-2496ED?logo=docker&logoColor=white)](#quick-start)

**[Visit the live site →](https://watchlylist.tech)**

</div>

---

## Features

### Lists and ratings
- **Nine categories:** movies, series, anime, manga, webtoons, books, games, comics and cartoons
- **Six-level ratings**, topped by *MUK*, reserved for the very best
- **List search and sorting:** A–Z, newest first or oldest first
- **Random picker** for when you can't decide what's next

### Discovery
- **Its own searchable catalog**, stored in PostgreSQL
- **Typo-tolerant search:** `intersteller` finds *Interstellar*, and Turkish letters are optional
- **Live fallback:** titles missing from the catalog are looked up in public sources and saved for next time
- **Home page** with trending titles, new games and suggestions based on your ratings

### Friends, chat and calls
- **Profiles** with a cover, avatar, bio, stats and top picks
- **Real-time direct and group chat** with image sharing
- **Voice and video calls** with 0–200% volume for each person
- **Screen sharing** with full screen, plus tab or system audio where the browser supports it

### Look and feel
- Six color themes, background music and a ringtone with its own volume
- Turkish and English interface

## Tech stack

| Layer | Technology |
|---|---|
| Web app | ASP.NET Core 8 MVC, Razor, Bootstrap, vanilla JavaScript |
| Data | PostgreSQL 16 (`pg_trgm`, `unaccent`, `btree_gin`), Entity Framework Core |
| Real time | SignalR |
| Calls | WebRTC, LiveKit, coturn |
| Catalog importer | PHP 8.3 |
| Hosting | Docker Compose, Caddy with automatic HTTPS |

## Quick start

You need [Docker](https://docs.docker.com/get-docker/) with Docker Compose.

```bash
git clone https://github.com/Asxeyt/WatchlyList.git
cd WatchlyList
docker compose up -d --build
```

Open **http://localhost:10000** and create an account. The database schema is created on first start.

No API keys are needed to try it. The catalog starts empty and grows as you search.

> The passwords and keys in `docker-compose.yml` are for local development only. Never use them on a public server.

## Filling the catalog

This repository contains **no catalog data**. The importer builds your own copy from public sources:

```bash
cp importer/.env.example importer/.env    # add your own API keys
docker compose run --rm importer help
docker compose run --rm importer anilist:anime
```

| Source | Content | Key |
|---|---|---|
| AniList | Anime, manga, webtoons | Not needed |
| [TMDB](https://www.themoviedb.org/settings/api) | Movies, series, cartoons | Free |
| [IGDB](https://dev.twitch.tv/console/apps) | Games | Free |
| [Comic Vine](https://comicvine.gamespot.com/api/) | Comics | Free |
| Open Library | Books, from its data dumps | Not needed |

Imports resume where they stopped. Full imports can take hours or days and use several gigabytes of storage.

## Configuration

Local settings work out of the box. These environment variables are optional:

| Variable | Purpose |
|---|---|
| `DATABASE_URL` | PostgreSQL connection URL. Without it the app uses SQLite, and the catalog is disabled |
| `SiteUrl` | Public address used in canonical links |
| `OMDB_API_KEY` | Extra source for live movie search |
| `GOOGLE_BOOKS_API_KEY` | Book descriptions |
| `CATALOG_LIVE_FALLBACK` | Set to `false` to search only the local catalog |
| `TRANSLATION_ENABLED` | Set to `false` to turn off automatic translation |

If you host your own copy, also change the domain in `wwwroot/robots.txt` and `wwwroot/sitemap.xml`.

## Deployment

`docker-compose.prod.yml` and the scripts in [`deploy/`](deploy) set up a complete Ubuntu server with HTTPS, a firewall, calls and nightly backups. Follow the [deployment guide](deploy/KURULUM.md) (in Turkish).

Production secrets live in `deploy/.env` on the server. That file is ignored by Git.

## Project structure

```text
Controllers/   Pages and JSON endpoints
Services/      Catalog, search, chat, calls and home feed
Hubs/          SignalR chat hub
Data/          EF Core context and database schema (structure only)
Models/        Database entities
ViewModels/    Data passed to the views
Views/         Razor pages
wwwroot/       CSS, JavaScript, images and audio
importer/      PHP catalog importer and its tests
deploy/        Server setup, update and backup scripts
```

## Versions

- **`main`** holds the current version, 3.0.0.
- **[`old`](https://github.com/Asxeyt/WatchlyList/tree/old)** holds the previous version.
- **[Releases](https://github.com/Asxeyt/WatchlyList/releases)** lists every tagged version.

## Credits

- Metadata comes from TMDB, AniList, MyAnimeList (Jikan), MangaDex, Kitsu, IGDB, Steam, Open Library, Google Books, TVMaze and Comic Vine.
- *Moonlight Sonata* performed by Paul Pitman for Musopen, public domain.
- Ringtone: [*Southwinds*](https://freesound.org/s/818842/) by Johnmode, CC0.

This product uses the TMDB API but is not endorsed or certified by TMDB.

---

<div align="center">Made by <a href="https://github.com/Asxeyt">Asxeyt</a></div>
