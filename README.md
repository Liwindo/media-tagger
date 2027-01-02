<div align="center">

<img src="server-app/medientagger/img/app.svg" width="96" height="96" alt="Media Tagger icon">

# Media Tagger

**Find photos, videos and memes in Nextcloud by what they show.**<br>
Local AI on your own PC tags them – the images never leave it, the tags are visible only to you.

[![License: AGPL-3.0-or-later](https://img.shields.io/badge/license-AGPL--3.0--or--later-6E7781)](LICENSE)
[![Latest release](https://img.shields.io/github/v/release/Liwindo/media-tagger?label=release&color=2DA44E)](https://github.com/Liwindo/media-tagger/releases/latest)
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)
![Nextcloud 33–35](https://img.shields.io/badge/Nextcloud-33%E2%80%9335-0082C9?logo=nextcloud&logoColor=white)
![Local AI with Ollama](https://img.shields.io/badge/AI-local%20with%20Ollama-000000?logo=ollama&logoColor=white)
[![CodeQL](https://img.shields.io/github/actions/workflow/status/Liwindo/media-tagger/github-code-scanning%2Fcodeql?label=CodeQL)](https://github.com/Liwindo/media-tagger/security/code-scanning)

[**Download**](https://github.com/Liwindo/media-tagger/releases/latest) ·
[Website](https://liwindo.github.io/media-tagger/) ·
[Installation](#installation) ·
[First steps](#first-steps) ·
[Privacy](#privacy)

[![Support Media Tagger on Ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/liwindo)<br>
<sub>Media Tagger is free and open source. If it is useful to you, you can support it on Ko-fi (no account needed) or through [GitHub Sponsors](https://github.com/sponsors/Liwindo).</sub>

</div>

## What it does

Search Nextcloud for *dog beach* and get the photos of a dog on a beach, even when they are called `IMG_2041.jpg`.
Search for a word from a meme or a screenshot, and that file appears too – in the Nextcloud web interface and in the
Android app.

For this, a Windows app analyses the photos, videos and memes in your Nextcloud sync folders on your own PC with local
AI models ([Ollama](https://ollama.com)). For each file, it stores three kinds of text in Nextcloud, visible only to
you:

| What is stored | Example | Found by a search for |
|---|---|---|
| **Tags** – terms from a fixed list, in English or German | Dog · Beach · Sea | *dog beach* |
| **Description** – one sentence about what the file shows | “A dog runs across a sandy beach towards the sea, past an ice cream kiosk.” | *ice cream kiosk* |
| **Text in the image** – writing the AI reads in the picture | GELATO (on the kiosk's sign) | *gelato* |

- 🔒 **Private** – the images go only to Ollama on your PC; Nextcloud receives only the text above, and other users
  of the server cannot see it. No cloud AI service, no telemetry.
- 🎯 **Precise** – one model suggests tags, a second one has to confirm each of them, and no AI tags are uploaded
  until you have reviewed a random sample.
- 🖥️ **The work happens on your PC** – the AI uses your PC's graphics card. The Nextcloud server only stores and
  searches the text; it needs no graphics card.
- 🔁 **Hands-off** – after the first run, new files are tagged by themselves, for example while the PC is idle.
- 🌍 **English and German** – for the tags and the user interface (German name: *Medientagger*).

<p align="center">
  <img src="docs/assets/app-review-en.png" width="720" alt="The review page of the Windows app: a drawn beach picture with its tags beach, sea, ice cream, sign and sun, its description and the text read in it, GELATO"><br>
  <sub>The review page of the Windows app, shown with made-up files: before any AI tags are uploaded, you click what is wrong in a random sample.</sub>
</p>

```mermaid
flowchart LR
    A["📁 Nextcloud sync folders<br>on your PC"] --> B["🖥️ Media Tagger for Windows<br>two local AI models (Ollama)"]
    B -- "tags, descriptions and texts from images" --> C["☁️ Your Nextcloud server<br>Media Tagger server app"]
    C --> D["🔎 Nextcloud search<br>web and Android app"]
```

The project has two parts:

| Part | What it does |
|---|---|
| **Windows app** | Picks the folders, analyses the files in two stages, lets you review a random sample before any AI tags are uploaded, and keeps tagging new files in the background. |
| **Nextcloud server app** (`medientagger`) | Stores the private tags, descriptions and texts from images per user and adds them to the Nextcloud search (Nextcloud 33 to 35). |

Both parts are required: the server app does not analyse any files itself and receives its data only from the
Windows app.

## Privacy

- **Your images stay on your PC.** They are only sent to Ollama on `127.0.0.1`. The original files are never changed.
- **Your Nextcloud server** receives the tags, a one-sentence description and the text read from each image, through a
  token that can only manage these tags and texts – it gives no access to the contents of your files. The token is stored encrypted in the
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
  - *Report a problem* opens the issue form on GitHub with the program, Windows, graphics card and Ollama versions in
    its address; the report the app shows reaches GitHub only if you paste it into the form and send it.

The full privacy notice is shown during setup and can be opened in the app (*Settings → General → Updates*).

## Accuracy

Wrong tags are worse than missing ones, so the app is built to avoid them.

> [!IMPORTANT]
> **No AI tags are uploaded until you have reviewed a sample.** The app draws about 50 random files from your folders,
> and you mark the wrong tags. Only if the share of wrong tags is below your limit (default 2%) does the full run
> upload tags. If it is not, a solution assistant helps (stricter settings, blocking terms, switching off areas).

- One model suggests tags, a second one has to confirm each tag with high certainty.
- Tags come from a fixed term list (page *Term list*). Names (celebrities, series, games, meme templates) are not
  tagged until you add them on the *Suggestions* page. The supplied term list contains no names. Both pages are shown
  in the view *All functions*.
- If you mark an uploaded tag as wrong later, it is removed from Nextcloud and never set again for that file.

## Requirements

| Component | Requirement |
|---|---|
| **System** | Windows 10 (version 2004 or later) or Windows 11, 64-bit |
| **Graphics card** | **At least 16 GB of video memory, 24 GB recommended**; NVIDIA recommended. With 24 GB both AI models work together. With 16 to 24 GB they mostly take turns, and each file takes about four times as long. Below 16 GB the app still offers the analysis, but it is not tested on such cards: it asks once before the first run. |
| **Memory and disk** | At least 16 GB RAM and about 20 GB of free disk space for Ollama and the AI models |
| **Nextcloud client** | The Nextcloud desktop client with your account set up (the app reads server, user and sync folders from it) |
| **Nextcloud server** | Version 33 to 35, where the Media Tagger server app can be installed |

## Installation

### 1. Server app

**From the Nextcloud App Store** (recommended): as an administrator, open *Apps*, search for “Media Tagger” and click
*Download and enable* – or on the command line:

```bash
sudo -u <webuser> php <nextcloud>/occ app:install medientagger
```

Nextcloud offers new versions under *Apps* → *Updates* (`occ app:update medientagger`).
The app's page: [apps.nextcloud.com/apps/medientagger](https://apps.nextcloud.com/apps/medientagger).

**By hand**, if you want to check the archive yourself: download `medientagger-<version>.tar.gz` from the
[releases page](https://github.com/Liwindo/media-tagger/releases), compare its SHA-256 with the one on the releases
page, then:

```bash
sudo tar -xzf medientagger-<version>.tar.gz -C <nextcloud>/apps/
sudo chown -R <webuser>:<webuser> <nextcloud>/apps/medientagger
sudo -u <webuser> php <nextcloud>/occ app:enable medientagger
```

For an update, delete the old `apps/medientagger` folder first and run `occ upgrade` instead of `app:enable`.
The tags stay in the database. If your Nextcloud has more than one apps folder (`apps_paths` in `config.php`), keep
`medientagger` in only one of them.

### 2. Windows app

Download `Medientagger-Setup-<version>.exe` from the [releases page](https://github.com/Liwindo/media-tagger/releases)
and run it. It installs for your Windows user only, without administrator rights. At the end, the setup assistant
opens and guides you through the rest.

### 3. Token

In Nextcloud: *Personal settings* → **Media Tagger** → **Create token**. Copy it – it is shown only once. Paste it into
the setup assistant (step *Token*). Create one token per PC; each PC appears with its name in the personal settings,
where you can rename it or revoke its token.

## First steps

The setup assistant opens on the first start and takes you through six steps:

1. **Language and view** – the language of the app and of the tags, and the view: *Simple* shows the steps to tagged
   photos and hides the settings for specialists; *All functions* also shows every setting and the pages *Term list*,
   *Suggestions* and *Diagnostics*. New installations start with *Simple*; you can switch at any time under
   *Settings → General → View*.
2. **Nextcloud account** – read from the Nextcloud desktop client
3. **Token** – see above
4. **AI & hardware** – installs Ollama and downloads the two AI models if they are missing (after asking you), and
   checks your graphics card
5. **Folders** – choose which sync folders to tag
6. **Trial run** – analyses the sample; then check it on the *Review* page: click the wrong tags and a wrong
   description, then *Reviewed, next*

Then start the **full run** on the *Analysis* page (tab *Full run*). It can be paused at any time and continues where it stopped, even
after a restart. While other programs need the graphics card or the memory, it waits and continues by itself; the
*Analysis* page names those programs. Tags and descriptions are uploaded while it runs. After that, the app tags new photos by itself (when the PC is idle,
at a fixed time or only by hand – your choice under *Settings → Analysis → New photos*).

**Searching:** in the Nextcloud web interface or the Android app, use the normal search. Matches appear in the section
“Media Tagger”. Several words narrow the search; words from the descriptions and from the text in an image are found
too. In the app, the search field on *Home* finds files by tag, description, file or folder name; *Search* or *Enter*
shows them on the *Files* page.

You can also add your own tags to any file on the *Files* page of the app or in the Nextcloud file sidebar. On the
*Review* page under *All analysed files* (view *All functions*), *Edit* below a description replaces the AI's sentence with your own (server
app 1.0.0 or later); the AI does not change it, and *Remove all AI data* leaves it.

The *Help* page of the app has these steps, a link to this guide, the report for a problem (see
[Reporting a problem](#reporting-a-problem)) and the privacy notice.

## Good to know

- **File types:** JPG, PNG, GIF, HEIC, WebP, BMP, TIFF, common video formats (MP4, MOV, MKV, AVI and more) and – if
  you switch it on – RAW. HEIC, WebP and RAW need the matching Windows extensions from the Microsoft Store (*HEIF
  Image Extensions* plus *HEVC Video Extensions*, which cost a small amount; *WebP Image Extensions*; *Raw Image
  Extension*). The app tells you which one is missing.
- **Size limits:** videos over 100 MB are skipped by default. Formats and limits are under
  *Settings → Analysis → File formats* (view *All functions*).
- **Files that are only online** (virtual files of the Nextcloud client) are never downloaded by the app. Choose
  *Always keep on this device* for the folder if you want them tagged.
- **Updating from 0.5.x:** files analysed before keep their tags and get only the new description. The full run
  does them after all open files; *Analysis → Add only the descriptions* does just them (about a second per file).
  With *Names on every image type* (*Settings → Analysis → Recognition*, view *All functions*), names from your term list are also recognised on photos;
  switching it on analyses the files again, and the trial run analyses the sample again for your review.
- **One analysing PC per Nextcloud account.** Each PC keeps its own database; two PCs would remove each other's tags.
  If another PC of your account has uploaded AI tags, the app names it and starts no full run and no background run
  on this PC until you confirm.
- **The “Tags” field in the Nextcloud file sidebar** shows Nextcloud's own system tags, which are visible to everyone
  on the server. Media Tagger keeps its private tags separately and shows them in its own sidebar tab.
- **Uninstalling:** *Windows Settings → Apps*. You are asked whether to delete the local data as well. Tags in Nextcloud
  stay; remove them first with *Settings → Nextcloud → Remove all AI data* in the app or *Remove all AI data* in the Nextcloud
  personal settings.

## Server app administration

Commands for Nextcloud's `occ`, run as the web server user (`sudo -u <webuser> php <nextcloud>/occ …`);
`occ list medientagger` lists them too, and so does *Administration settings → Media Tagger*.

| Command | What it does |
|---|---|
| `medientagger:token <user> --list` | Lists the tokens of a user: id, name of the PC, created, last used, last AI upload – never a token itself. |
| `medientagger:token <user> --create` | Creates another token for the user and shows it once; the other tokens stay valid. Users create their own under *Personal settings → Media Tagger*. |
| `medientagger:token <user> --revoke=<id>` | Revokes one token (id from `--list`); `--revoke-all` revokes all tokens of the user. |
| `medientagger:purge --orphans` | Deletes the tags, descriptions and texts from images of deleted files; also runs every day by itself. |
| `medientagger:purge --user=<user> --force` | Deletes all tags, descriptions, texts from images and tokens of one user. Deleting a Nextcloud user does the same. |
| `medientagger:purge --all --force` | Deletes these data of all users, for example before uninstalling the app. |
| `medientagger:tag <user> <path> <tag> …` | For tests: adds own tags to a file; `--remove` removes them, `--list` lists the tags of the file. |

Rejected tokens count as failed logins in Nextcloud's brute-force protection and appear in `nextcloud.log` as
`Login failed: Media Tagger token missing, unknown or revoked`; the fail2ban filter from Nextcloud's admin manual
recognises them. `occ security:bruteforce:reset <ip>` lifts a throttle at once.

## Building from source

<details>
<summary>Build the Setup.exe and the server app archive yourself</summary>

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
without a Setup.exe; `-Iscc <path to ISCC.exe>` helps if Inno Setup is not in its usual folder.

**Server app** (needs the Git clone: the archive carries the time of the last commit):

```powershell
powershell -ExecutionPolicy Bypass -File server-app\build.ps1 -ExpectContent server-app\archive.sha256
```

This writes `medientagger-<version>.tar.gz` to `server-app\build` and prints its SHA-256. With `-ExpectContent`, the
build stops unless the archive contains exactly the files of the tested release.

</details>

## Reporting a problem

In the app, **Help → Report a problem** shows a short report – versions, graphics card, Ollama, the settings that
change the analysis, the end of the last runs and the number of warnings and errors – then copies it and opens the
issue form with the version fields filled in. The report contains no photos, file or folder names, tags, server
addresses or credentials. Problems with the server app have their own form. Ideas and questions go to
[Discussions](https://github.com/Liwindo/media-tagger/discussions).

## License

GNU Affero General Public License v3.0 or later – see [LICENSE](LICENSE). The Windows app ships the license notices of
the components it includes in its `Licenses` folder. Ollama (MIT) and the AI models (Qwen3-VL and Gemma 4, both
Apache-2.0) are not part of the package; the setup assistant downloads them from their official sources.

## Reporting a vulnerability

Please report security vulnerabilities privately through **Security → Report a vulnerability** in this repository,
not as a public issue. Supported versions: the latest release of the Windows app and of the server app – see the
[security policy](SECURITY.md).
