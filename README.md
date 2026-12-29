# YouBU

Batch uploader for YouTube: drop in files or folders, choose a playlist and visibility for each video or for a
whole selection, press Start. Videos are uploaded one after another, added to their playlists and published.

Windows 10/11 x64, needs the .NET 8 Desktop Runtime.

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg?style=flat-square)](LICENSE)
[![Patreon](https://img.shields.io/badge/Support-Patreon-orange?style=flat-square)](https://patreon.com/chirick)
[![Ko-fi](https://img.shields.io/badge/Support-Ko--fi-red?style=flat-square)](https://ko-fi.com/chirick)
[![YouTube](https://img.shields.io/badge/YouTube-Channel-red?style=flat-square)](https://www.youtube.com/chirick86)
[![Twitch](https://img.shields.io/badge/Twitch-Channel-9146FF?style=flat-square)](https://www.twitch.tv/chirick86)

## Download

Take `YouBU.zip` from the [latest release](https://github.com/chirick86/YouBU/releases/latest) and unpack it to any folder you can write to.
YouBU looks for a new version at every start; when there is one, an update button appears in the toolbar.

## Start

Press the person icon (*Sign in with Google*) and finish in the browser. That is all; the sign-in is remembered.
Google may warn that the app is not verified: choose *Advanced* and continue. The sign-in page shows the name
*Batch Video Uploader*.

All users of the built-in key share 100 uploads a day. To have that limit for yourself, press the key icon
and follow its steps to add a key from your own free Google Cloud project.

## Good to know

- Upload one test video first and check in YouTube Studio that it stays public.
- The API allows 100 uploads per project per day; the counter resets at midnight Pacific Time.
  The channel has its own, unpublished daily limit. When either is reached the queue pauses and is kept.
- An interrupted upload continues from the same place, also after a restart. Changing the title, visibility,
  description or the file itself starts that video again.
- A video that YouTube has accepted is not uploaded again, even if adding it to the playlist failed.
- *Scheduled* videos stay private until the chosen local time.
- *Notify subscribers* is off by default.
- The last toolbar icon switches the theme: A (same as Windows), sun (light), moon (dark). Coloured elements use the Windows accent colour.

The queue, log, API key and sign-in token are in `%LOCALAPPDATA%\YouBU`. The token is encrypted for the current Windows user.

## Build

`.\build.ps1` runs the tests and writes `dist\YouBU.exe`. The Google key is not in the repository: put an OAuth key of the
*Desktop app* type next to the script as `client_secret.json` and it is built in. Without it the app asks for a key.
`.\release.ps1` builds, commits, pushes and publishes a release with today's date as the version; `-DryRun` only builds.

## License

[MIT](LICENSE)

[Privacy policy](https://chirick86.github.io/YouBU/privacy.html)
