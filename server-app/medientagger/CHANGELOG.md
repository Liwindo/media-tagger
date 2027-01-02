# Changelog

All notable changes of the Media Tagger server app. The headings are the versions in `appinfo/info.xml`.

## 1.2.0

### Added

- *Admin documentation* in the app management and the app store leads to the `occ` commands of this app.
- The administration settings have a section *Media Tagger*: what users need, the `occ` commands, and that disabling
  or removing the app deletes no data.
- After removing a tag in the *Media Tagger* tab of the Files sidebar, a button adds it back as an own tag.
- The tab says that only the user can see its content; without a token it also links the personal settings, where the
  token is created.

### Changed

- Personal settings: when Nextcloud asks for the password before a change, the page asks next to the button (instead
  of Nextcloud's deprecated dialog); messages appear under the buttons of their section, errors and successes in
  Nextcloud's colours; the steps download, create a token, paste it; a new PC is marked *New*; large numbers with
  digit grouping; without AI data a single line.
- A session signed in with an app password gets the reason instead of a password prompt.
- One name for the Windows app, “text in the image” and “texts from images” instead of “image text”, and the paths in
  the Windows app as it names them (*Settings → Nextcloud → Token*), also in the help of `occ`.
- Sidebar tab: a rejected tag is explained under the field with the character that is not allowed; the hint about
  removed AI tags shows only with AI tags; smaller headings, a larger remove button; a file that is gone says why and
  offers no field.
- The notification for the admins after the installation is shorter.
- The app store shows pictures of the current Windows app.

### Fixed

- Empty sections *Description* and *Text read in the image* appeared in the sidebar tab.
- The text of the yellow box with a new token was grey.

## 1.1.0

### Added

- After the installation every admin gets one Nextcloud notification: this server app does not analyse any files
  itself, each user needs the Media Tagger app for Windows. It links the project page and the personal settings.
- The *Media Tagger* tab in the Files sidebar says where tags, descriptions and image texts come from and links the
  Windows app, as long as the file has no tags and no PC is connected to the account.

### Changed

- The personal settings link the part of the project page for the Windows app, in German for German users; their texts
  are shorter.
- App store page: shorter text with the Windows app first, the categories Files, Multimedia and Search, and three
  pictures of the Windows app.

### Fixed

- A search for a number, such as a year, failed with an error; it now finds the files tagged with it.
- A session signed in with an app password (a desktop or mobile client) can no longer create, rename or revoke tokens
  or remove the AI data in the personal settings, as with Nextcloud's own app passwords.
- A description of the models no longer replaces or removes an own description that another PC stored at the same
  moment: the check of the source is part of the same database statement.
- The question before revoking a token and the label of the remove button show names and tags with `$` characters as
  they are.

## 1.0.0

### Added

- Own descriptions: a description has a source, `ai` (written by the models) or `manual` (written by the user in the
  desktop app). `POST /api/v1/descriptions/apply` takes an optional `source` per item (missing = `ai`, any other value
  rejects the request); `whoami` lists the feature `descriptionSources`. Existing descriptions are the models'.

### Changed

- Like with the tags, the models never take what is the user's: a description with source `ai` neither replaces nor
  removes one with source `manual`. A user's own description does not count as an AI upload of the PC.
- "Remove all AI data" in the personal settings removes only the descriptions of the models, and the settings count
  only those; the page says that own descriptions stay like own tags.
- The app store page links to the project page (https://liwindo.github.io/media-tagger/) for the Windows app and as its
  website, instead of straight to the release.
- The app store description starts with what the app is good for (a search example) and says in bold that this app
  does not analyse any files itself; for the Windows app it recommends a graphics card with 24 GB of video memory
  (at least 16 GB).
- German: an error on the personal settings page reads "Ein Fehler ist aufgetreten" instead of "Etwas ist
  schiefgegangen".

## 0.6.0

### Added

- Descriptions: the desktop app can store one sentence per file about what the image shows
  (`POST /api/v1/descriptions/apply`, same rules and limits as `texts/apply`; `whoami` lists the feature
  `descriptions`). They are private like the tags and kept in a table of their own (`medientagger_descriptions`).
- The Nextcloud search also finds files by a word of their description and shows the matching part of it.
- The Files sidebar shows the description under the heading "Description", above the text read in the image.

### Changed

- "Remove all AI data" in the personal settings, deleting a user, `occ medientagger:purge` and the daily cleanup of
  deleted files include the descriptions; the personal settings count them.
- The app store shows a title image (`<screenshot>` in `appinfo/info.xml`), and its German description names the app
  "Media Tagger" like the heading of the store page.
- The personal settings and the store description say that the app stores descriptions and image texts besides the
  tags.

## 0.5.3

### Added

- The GitHub Sponsors donation page in `appinfo/info.xml` again, next to Ko-fi.
- Where to get the desktop app: the app store description explains that this app is one of two parts and how they
  work together, with a link to the download of the Windows app; `appinfo/info.xml` names the project website; the
  personal settings link the download as well.

## 0.5.2

### Removed

- The GitHub Sponsors donation page in `appinfo/info.xml`; Ko-fi remains the donation page.

## 0.5.1

### Added

- `appinfo/info.xml` names the bug tracker and the source repository (https://github.com/Liwindo/media-tagger) and
  the donation pages (Ko-fi and GitHub Sponsors) for the app store.

### Changed

- Wording: the hint in the Files sidebar now reads "Media Tagger does not add back AI tags that you remove here.";
  the German confirmation before revoking a token refers to "the PC" of that token; the help of
  `occ medientagger:purge --user` says that it deletes all tokens of the user.

### Removed

- The one-time import from the predecessor app and its older token format: tokens that do not start with
  `medientagger_` are no longer accepted. A PC that still uses such a token needs a new one from the personal
  settings.

## 0.5.0

### Added

- One token per PC: creating a token no longer replaces the existing one. The personal settings list the tokens with
  the name of their PC, when they were created and last used and when their PC last uploaded AI tags; each one can be
  renamed and revoked on its own (at most 20 per user).
- The desktop app enters the name of its PC when the token is saved there (`POST /api/v1/device`, only while the
  token has no name - a name chosen in the settings stays). `whoami` names this PC and the user's other PCs with their
  last upload of AI data, so that the desktop app can warn when a second PC analyses the same account.
- `occ medientagger:token <user> --list` lists the tokens (id, name, times - never a token).
- A missing, unknown or revoked token is logged as a warning `Login failed: Media Tagger token missing, unknown or
  revoked` (with the client's address, as every Nextcloud log entry) - the fail2ban filter of Nextcloud's admin manual
  matches it. As before, each such request also counts as a failed attempt in Nextcloud's brute-force protection.

### Changed

- `occ medientagger:token`: `--create` adds a token, `--revoke=<id>` revokes one, `--revoke-all` revokes all (before:
  `--create` replaced the only token, `--revoke` without a value revoked it).
- The update keeps every existing token valid; a token of a user with AI tags counts as having uploaded them.
- Licensed under the GNU Affero General Public License, version 3 or later: `appinfo/info.xml` names it with its SPDX
  identifier `AGPL-3.0-or-later` (before: `agpl`), and the license text is in the app folder (`LICENSE`).

## 0.4.3

### Changed

- The daily cleanup of tags and image texts of permanently deleted files asks Nextcloud's public file cache API
  (`OCP\Files\Cache\IFileAccess`) instead of reading the core table `filecache` (app store rule: only the public API).
  Files in the trash bin keep their tags and image texts, as before.
- The app store summary and description name the image texts the app stores besides the tags.

## 0.4.2

### Changed

- Texts match the desktop app: the token goes into "Setup → Token" there (not "API token"), and the tags you set
  yourself are called "your own tags" (not "manual tags"), in the personal settings and in `occ medientagger:token`.

## 0.4.1

### Fixed

- Unified search with several terms: files were missing when one term (e.g. an image type) was on more than 5,000
  files. Such a term is now checked against the files of the narrower terms.
- `occ medientagger:tag` refuses folders (like the API and the sidebar) and reports paths it may not access instead of
  ending with a stack trace.

## 0.4.0

### Added

- Private image text search: the desktop app uploads the text it read in an image; the unified search finds the file
  by words of that text and shows the matching excerpt.
- Personal settings, section "Media Tagger": create the token for the desktop app (shown only once, never readable
  again) and revoke it; remove all AI tags and image texts of your own account. Both need a password confirmation.
- "Media Tagger" tab in the Files sidebar: the tags of a file (AI tags marked) and its image text; add your own tags
  and remove any tag.

### Changed

- Unified search: every search term must start a tag or a word of the image text of a file.
- Cleanup of deleted files, deleted users and `occ medientagger:purge` include the image texts.

## 0.3.2

### Fixed

- Only one plain `<name>` in `info.xml`: Nextcloud showed the multilingual name as raw data in the update overview.

## 0.3.1

### Added

- German translations, informal (`de`) and formal (`de_DE`).
- `whoami` reports the account language, so the desktop app follows it.

## 0.3.0

### Changed

- New app id `medientagger` with its own tables, commands and API paths.

## 0.2.0

### Added

- API token for the desktop app (only its hash is stored), API to resolve paths and to read and change tags.
- Daily cleanup of tags of deleted files; data of deleted users is removed.
- Support for Nextcloud 33 to 35.

## 0.1.0

### Added

- Private tags per user and a unified search provider for them.
