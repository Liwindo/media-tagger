# Media Tagger

Local AI tagging for Nextcloud. A Windows app analyses the photos, videos and memes in your Nextcloud sync folders on
your own PC with local vision models ([Ollama](https://ollama.com)) and stores the tags **privately** in Nextcloud:
visible only to you and searchable in the Nextcloud web interface and the Android app. Image data goes only to the
local Ollama; Nextcloud receives the tags and the texts read from the images.

The project has two parts:

- **Windows app** – picks the folders, analyses the files in two stages (one model suggests, a second one confirms),
  lets you review a random sample before anything is uploaded, and keeps tagging new files in the background.
- **Nextcloud server app** (`medientagger`) – stores the private tags and image texts per user and adds them to the
  Nextcloud search (Nextcloud 33 to 35).

Tags in English or German; user interface in English and German (German name: *Medientagger*).

## Privacy

- **Your images stay on your PC.** They are only sent to Ollama on `127.0.0.1`. The original files are never changed.
- **Your Nextcloud server** receives the tags and the text read from each image, through a token that can only manage
  these tags and texts – it gives no access to the contents of your files. The token is stored encrypted in the
  Windows Credential Manager. While a token has no name, the app also sends the Windows computer name of the PC as
  its name, so that you can tell your PCs apart in the Nextcloud personal settings; you can rename it there.
- **Tags are private:** other users of the same Nextcloud server cannot see them.
- **No telemetry.** The developers receive nothing.
- **Other services, and only these:**
  - The weekly check for new versions asks GitHub (GitHub sees your IP address and the program version). You can turn
    it off during setup and later in the app.
  - Ollama, the AI models and the public list of popular meme templates (imgflip) are downloaded only when you click
    the button for it.
  - The donation page opens in your browser only when you click it.

The full privacy notice is shown during setup and can be opened in the app (*Setup → Updates*).

## Accuracy

Wrong tags are worse than missing ones, so the app is built to avoid them:

- One model suggests tags, a second one has to confirm each tag with high certainty.
- Tags come from a fixed term list. Names (celebrities, series, games, meme templates) are not tagged until you
  approve them on the *Approvals* page. The supplied term list contains no names.
- **Nothing is uploaded until you have reviewed a sample.** The app draws about 50 random files from your folders, and
  you mark the wrong tags. Only if the share of wrong tags is below your limit (default 2%) does the full run upload
  tags. If it is not, a solution assistant helps (stricter settings, blocking terms, switching off areas).
- If you mark an uploaded tag as wrong later, it is removed from Nextcloud and never set again for that file.

## Requirements

- Windows 10 (version 2004 or later) or Windows 11, 64-bit
- A graphics card with **at least 16 GB of video memory**; 20 GB or more recommended, NVIDIA recommended. With
  16–20 GB the analysis is slower, below that very slow (the app warns but does not stop you).
- At least 16 GB RAM and about 20 GB of free disk space for Ollama and the AI models
- The Nextcloud desktop client with your account set up (the app reads server, user and sync folders from it)
- A Nextcloud server, version 33 to 35, where the Media Tagger server app can be installed

## Installation

### 1. Server app

- **Nextcloud App Store:** *Apps* → search for “Media Tagger” → *Download and enable* (once it is published there).
- **Manually** (administrator with shell access): download `medientagger-<version>.tar.gz` from the releases page,
  compare its SHA-256 with the one on the releases page, then:

  ```bash
  sudo tar -xzf medientagger-<version>.tar.gz -C <nextcloud>/apps/
  sudo chown -R <webuser>:<webuser> <nextcloud>/apps/medientagger
  sudo -u <webuser> php <nextcloud>/occ app:enable medientagger
  ```

  For an update, delete the old `apps/medientagger` folder first and run `occ upgrade` instead of `app:enable`.
  The tags stay in the database.

### 2. Windows app

Download `Medientagger-Setup-<version>.exe` from the releases page and run it. It installs for your Windows user only,
without administrator rights. At the end, the setup assistant opens and guides you through the rest.

### 3. Token

In Nextcloud: *Personal settings* → **Media Tagger** → **Create token**. Copy it – it is shown only once. Paste it into
the setup assistant (step *Token*). Create one token per PC; each PC appears with its name in the personal settings,
where you can rename it or revoke its token.

## First steps

The setup assistant opens on the first start and takes you through six steps:

1. **Language** of the app and of the tags
2. **Nextcloud account** – read from the Nextcloud desktop client
3. **Token** – see above
4. **AI & hardware** – installs Ollama and downloads the two AI models if they are missing (after asking you), and
   checks your graphics card
5. **Folders** – choose which sync folders to tag
6. **Trial run** – analyses the sample; then check it on the *Review* page: click the wrong tags, then *Reviewed, next*

Then start the **full run** on the *Analysis* page. It can be paused at any time and continues where it stopped, even
after a restart. Tags are uploaded while it runs. After that, the app tags new photos by itself (when the PC is idle,
at a fixed time or only by hand – your choice under *Setup → New photos*).

**Searching:** in the Nextcloud web interface or the Android app, use the normal search. Matches appear in the section
“Media Tagger”. Several words narrow the search; words from the text in an image are found too.

You can also add your own tags to any file on the *Files* page of the app or in the Nextcloud file sidebar.

## Good to know

- **File types:** JPG, PNG, GIF, HEIC, WebP, BMP, TIFF, common video formats (MP4, MOV, MKV, AVI and more) and – if
  you switch it on – RAW. HEIC, WebP and RAW need the matching Windows extensions from the Microsoft Store (*HEIF
  Image Extensions* plus *HEVC Video Extensions*, which cost a small amount; *WebP Image Extensions*; *Raw Image
  Extension*). The app tells you which one is missing.
- **Size limits:** videos over 100 MB are skipped by default; the limits can be changed under *Setup → File formats*.
- **Files that are only online** (virtual files of the Nextcloud client) are never downloaded by the app. Choose
  *Always keep on this device* for the folder if you want them tagged.
- **One analysing PC per Nextcloud account.** Each PC keeps its own database; two PCs would remove each other's tags.
  If another PC of your account has uploaded AI tags, the app names it and starts no full run and no background run
  on this PC until you confirm.
- **The “Tags” field in the Nextcloud file sidebar** shows Nextcloud's own system tags, which are visible to everyone
  on the server. Media Tagger keeps its private tags separately and shows them in its own sidebar tab.
- **Uninstalling:** *Windows Settings → Apps*. You are asked whether to delete the local data as well. Tags in Nextcloud
  stay; remove them first with *Setup → Remove all AI tags* in the app or *Remove all AI data* in the Nextcloud
  personal settings.

## Building from source

The releases are built by GitHub Actions from this repository ([release.yml](.github/workflows/release.yml)). You
can build the same files on Windows yourself. You need Git, the .NET SDK in exactly the version named in
`windows-app/global.json` and, for the Setup.exe, Inno Setup 6 in the version named in `windows-app/package.sha256`
(line `# inno`). Clone without line-ending conversion, otherwise the files differ from the tested build:

```powershell
git -c core.autocrlf=false clone https://github.com/Liwindo/media-tagger.git
cd media-tagger
```

**Windows app:**

```powershell
powershell -ExecutionPolicy Bypass -File windows-app\build.ps1 -Fingerprint windows-app\package.sha256
```

This writes `Medientagger-Setup-<version>.exe` to `windows-app\out`. With `-Fingerprint`, the build stops if the
.NET SDK, Inno Setup or any file of the app differs from the tested release. `-PackageOnly` builds the app files
without a Setup.exe; `-Iscc <path to ISCC.exe>` helps if Inno Setup is not in its usual folder. A Setup.exe you
build yourself is not signed.

**Server app** (needs the Git clone: the archive carries the time of the last commit):

```powershell
powershell -ExecutionPolicy Bypass -File server-app\build.ps1 -ExpectContent server-app\archive.sha256
```

This writes `medientagger-<version>.tar.gz` to `server-app\build` and prints its SHA-256. With `-ExpectContent`, the
build stops unless the archive contains exactly the files of the tested release.

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by
[SignPath Foundation](https://signpath.org/).

- Committers and reviewers: [Liwindo](https://github.com/Liwindo)
- Approvers: [Liwindo](https://github.com/Liwindo)

Every signed Setup.exe is built by GitHub Actions from a tagged commit of this repository
([release.yml](.github/workflows/release.yml)) and signed only after a manual approval. Privacy policy: see
[Privacy](#privacy); the full notice is shown during setup, where the weekly update check can be turned off.

## License

GNU Affero General Public License v3.0 or later – see [LICENSE](LICENSE). The Windows app ships the license notices of
the components it includes in its `Licenses` folder. Ollama (MIT) and the AI models (Qwen3-VL and Gemma 4, both
Apache-2.0) are not part of the package; the setup assistant downloads them from their official sources.

## Support

[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/liwindo)

Media Tagger is free. If it is useful to you, you can support its development on
[Ko-fi](https://ko-fi.com/liwindo) (no account needed).

## Security

See [SECURITY.md](SECURITY.md).
