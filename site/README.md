# Arena stats site

A small React + TypeScript site (built with Vite) showing the leaderboard,
players, matches and live game servers, read from the game's web service
(`src/Arena.Api`). It only reads: it never logs in or changes anything.

```powershell
npm install
npm run dev     # http://localhost:5173, expects the web service on http://localhost:5080
npm test        # Vitest + React Testing Library, with a pretend web service
npm run build   # plain files in dist/, for any web host
```

Set `VITE_API_URL` when building for a web service somewhere else, and add
the site's address to the web service's `Cors:AllowedOrigins`.

- `src/api.ts`: the web service's answers, and one function per kind of data
- `src/useApi.ts`: loading, errors, refreshing, and cancelling on page change
- `src/router.ts`: pages after the `#` in the address, no routing library
- `src/pages/`: Leaderboard (home, with game servers), Player, Match, RecentMatches
