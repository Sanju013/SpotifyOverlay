# Spotify Overlay

A small always-on-top window for Spotify on Windows. It shows the current song with synced lyrics and lets you control playback without opening Spotify.

## Features

- Previous, play/pause, next, a draggable timing bar and Spotify's volume
- Lyrics that follow the song, from [LRCLIB](https://lrclib.net); click a line to jump to it
- Lyrics-only mode that floats over other windows, at any place and size
- Song search with suggestions while you type; play a song now or queue it to play next
- Switch from lyrics to the song's YouTube video
- Says when you are offline and picks up again by itself when the connection returns
- Opens when Spotify opens, hides when you close Spotify, and never covers more than a quarter of the screen

## Requirements

- 64-bit Windows 10 (version 2004 or later) or Windows 11, with the Spotify desktop app
- Spotify Premium, for search and the queue only
- [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/), for video only (Windows 11 already has it)

## Install

1. **[Download the latest version](https://github.com/Sanju013/SpotifyOverlay/releases/latest)**: under **Assets**, click the file ending in `win-x64.zip`.
2. Right-click the zip, choose **Extract All**, and keep the folder somewhere permanent, such as Documents.
3. Open Spotify, then double-click `SpotifyOverlay.exe`.

You do not need to install anything else. Windows may show "Windows protected your PC" because this free app is not signed. If you downloaded it from this page, choose **More info**, then **Run anyway**.

To start it with Windows, press Win+R, open `shell:startup` and put a shortcut to `SpotifyOverlay.exe` there. It stays hidden until Spotify opens.

To update, quit the overlay and replace the folder with the new version. Your settings are kept.

Controls, lyrics and volume work straight away. Search and the queue need the setup below.

## Set up search

Spotify only allows search through its official API, so you need your own free Client ID.

1. Open the [Spotify Developer Dashboard](https://developer.spotify.com/dashboard), log in and choose **Create app**.
2. Enter any name and description, set the redirect URI to `http://127.0.0.1:8934/callback` and tick **Web API**.
3. Copy the **Client ID** (not the secret) into a text file saved as `%LOCALAPPDATA%\SpotifyOverlay\client-id.txt`. Create the folder if it is not there.
4. Type a song in the overlay and press Enter. Your browser opens Spotify's sign-in page the first time, and again every 6 months. After that, suggestions appear as you type.

## Set up direct video (optional)

Without a key, the video button lists YouTube's results and you pick one. To play the top match directly:

1. Create a project in the [Google Cloud console](https://console.cloud.google.com) and enable the **YouTube Data API v3**.
2. Create an API key and restrict it to that API.
3. Save the key as `%LOCALAPPDATA%\SpotifyOverlay\youtube-key.txt`.

The free key has a daily search limit.

## How to use it

| To do this | Do this |
|---|---|
| Move or resize the window | Drag it, or drag an edge |
| Jump within a song | Drag the timing bar, or click a lyric |
| Play another song | Type it in the search box and click a suggestion |
| Play a song next | Search for it and click its queue button (a box over two lines), then press Next. A tick shows it was added |
| Go back from the search results | Press Esc |
| Fix lyrics that run late or early | Right-click the player or the floating lyrics and pick sooner or later, 0.5 seconds per click. It is remembered for that song |
| Watch the video | Click the camera button; click it again for lyrics |
| Float only the lyrics | Click the microphone button |
| Leave floating lyrics | Hover over them and click **Back to player** |
| Hide the overlay | Click X |
| Show it again | Run `SpotifyOverlay.exe` again |
| Quit completely | Right-click the player and choose **Quit until next sign-in** |

## Good to know

- Games in exclusive fullscreen can cover the overlay. Use the game's borderless mode instead.
- The floating lyrics catch mouse clicks, including in the empty space around the text.
- The volume bar changes Spotify's level in the Windows volume mixer, so Spotify's own slider does not move.
- The overlay does not list the queued songs. Open Spotify to see or reorder them.
- Not every song has lyrics, and some have lyrics without timing.
- Without internet the overlay says you're offline. Controls keep working, and lyrics, searches and videos continue when the connection returns.
- YouTube may show ads or ask you to sign in for some videos.

## Privacy

- Song names, artists and lengths go to LRCLIB to find lyrics. What you type in the search box goes to Spotify, also while you are typing. The video button sends the song's name and artist to YouTube.
- Your Client ID, YouTube key and Spotify sign-in stay in `%LOCALAPPDATA%\SpotifyOverlay`, outside this folder. The sign-in is encrypted for your Windows account.
- To remove everything, quit the overlay, then delete that folder, this folder and the startup shortcut.

## Build it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). Clone this repository, open a terminal in its folder and run:

```
dotnet publish -c Release -o app
```

This makes a small version in `app` that uses the .NET on your PC. `app\SpotifyOverlay.exe --test` runs the self-check; exit code 0 means it passed.

The download is made with:

```
dotnet publish -c Release --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o release
```

This is an unofficial, non-commercial project. It is not connected to Spotify, YouTube or LRCLIB.

Made by Sanju Kasyap. Released under the [MIT licence](LICENSE).
