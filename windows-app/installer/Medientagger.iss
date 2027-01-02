; Installer of the Medientagger desktop app (Inno Setup, per user without admin rights,
; Ollama/models/codecs are installed by the app's setup assistant, uninstall asks about local data - default keep).
; Build only through windows-app\build.ps1: it publishes the checked package and passes
;   AppVersion      <Version> of Directory.Build.props
;   AppFiles        the published package (exactly publish-manifest.txt)
;   FileListSource  the package's file list -> installed as medientagger.files (cleanup of the previous version)
;   OutputDir       where Medientagger-Setup-<version>.exe goes
; No machine paths in here; nothing is downloaded by the installer.

#ifndef AppVersion
  #error AppVersion missing - build with windows-app\build.ps1
#endif
#ifndef AppFiles
  #error AppFiles missing - build with windows-app\build.ps1
#endif
#ifndef FileListSource
  #error FileListSource missing - build with windows-app\build.ps1
#endif
#ifndef OutputDir
  #error OutputDir missing - build with windows-app\build.ps1
#endif

#define AppExe "Medientagger.exe"
#define FileList "medientagger.files"
#define Pointer "medientagger.local.json"
; the choices of the page "Privacy", taken over and deleted by the program at its next start (SetupChoices.FileName)
#define Choices "setup-choices.json"

  #define AppGuid "{60199312-6FF9-46D2-B2BF-EADFB4075C5B}"
  #define DisplayName "{cm:AppName}"
  #define FolderName "Medientagger"
    #define OutputSuffix ""
; "{{" is Inno's escaped "{" in [Setup]
#define AppId "{" + AppGuid

[Setup]
AppId={#AppId}
AppName={#DisplayName}
AppVersion={#AppVersion}
AppVerName={#DisplayName} {#AppVersion}
AppPublisher=Medientagger contributors
VersionInfoVersion={#AppVersion}
VersionInfoProductName=Medientagger
; Per user, never elevated: %LOCALAPPDATA%\Programs\Medientagger - the pointer file next to the program stays
; writable. No switch to an all-users installation.
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#FolderName}
UsePreviousAppDir=yes
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Windows 10 2004 or later (README, prerequisites)
MinVersion=10.0.19041
OutputDir={#OutputDir}
OutputBaseFilename=Medientagger-Setup-{#AppVersion}{#OutputSuffix}
SetupIconFile=..\src\Medientagger.App\Assets\medientagger.ico
; The program's license (AGPL-3.0-or-later) before installing: shown,
; not to be accepted - AGPL section 9 asks no acceptance for running the program. The same text and the third-party
; notices are installed with the package in {app}\Licenses (card "About" of the setup page).
InfoBeforeFile=..\src\Medientagger.App\Licenses\LICENSE.txt
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#DisplayName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; The program hides in the notification area when its window is closed: it is ended with "--quit" (below), not
; through the Restart Manager.
CloseApplications=no
RestartApplications=no
SetupLogging=yes
ShowLanguageDialog=auto

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"

[CustomMessages]
en.AppName=Media Tagger
de.AppName=Medientagger
en.StillRunning=Media Tagger is still running and did not end within a minute. Please quit it with its icon in the notification area and try again.
de.StillRunning=Der Medientagger läuft noch und hat sich nicht innerhalb einer Minute beendet. Bitte über sein Symbol im Infobereich beenden und es erneut versuchen.
en.DeleteDataQuestion=Also delete the local data of Media Tagger on this PC?%n%nThat is the database with the analysis state and its backups, the logs, the settings of this PC and the stored token. A new installation then analyses everything again.%n%nAlways kept: settings in a Nextcloud folder, Ollama and the AI models, the tags in Nextcloud.
; The page "Privacy" (new installations only): the privacy notice of PRIVACY.txt without its heading - one line per
; paragraph (PrivacyNoticeTests keeps it equal to the file) - and the switch of the update check (same text as in the program).
en.PrivacyCaption=Privacy
de.PrivacyCaption=Datenschutz
en.PrivacyDescription=What Media Tagger sends, and where
de.PrivacyDescription=Was der Medientagger sendet und wohin
en.PrivacySubCaption=Please read the privacy notice. You can switch off the update check below.
de.PrivacySubCaption=Bitte lesen Sie den Datenschutzhinweis. Die Update-Prüfung können Sie unten abschalten.
en.UpdateCheckOption=Look for new versions of Media Tagger and Ollama once a week
de.UpdateCheckOption=Einmal pro Woche nach neuen Versionen von Medientagger und Ollama suchen
en.PrivacyText=Media Tagger runs on your PC. Its authors receive no data from it: no telemetry, no usage statistics, no crash reports, no account with the authors.%n%nWhat goes where:%n%n- Your own Nextcloud server (the one you set up): the tags, the descriptions (one sentence per file on what it shows), the texts from images and the paths of the analysed files, sent with the token you created there. While that token has no name, Media Tagger also sends the name of this PC (its Windows computer name) as the token's name; you can rename it there. The server app keeps them per user in your Nextcloud's database and sends nothing elsewhere. Media Tagger does not send the photos and videos themselves - your Nextcloud client syncs them as before.%n%n- Ollama on this PC: the photos and videos to be analysed. Media Tagger talks to Ollama only on this PC (127.0.0.1); nothing leaves it.%n%n- GitHub, while the update check is on: a minute after the program starts, if the last successful check was a week ago or longer, if the last check failed, or if it found a newer version that is not installed yet. Each check sends one request for the newest version of Media Tagger and, while Ollama is running, one for that of Ollama. The button Check now under Settings > General > Updates sends them at any time, also while the check is off. GitHub sees your IP address and the program version, nothing else. You can switch the check off when installing and at any time under Settings > General > Updates. GitHub's privacy statement applies.%n%n- Only when you click a button: the list of popular meme templates from imgflip, the Ollama installer from GitHub, the AI models from Ollama, pages of the Microsoft Store, the guide and the release notes on GitHub and the donation page on Ko-fi in your browser. These services see your IP address; their own privacy statements apply.%n%n- Only when you report a problem (Help > Report a problem): the form on GitHub opens in your browser with the program version, the Windows version, the graphics card and the Ollama version in its address. The report the program shows before contains no photos, file or folder names, tags, server addresses or credentials; GitHub receives it only if you paste it into the form and send it.%n%nKept on this PC: the database with the analysis state and its backups, the logs and the settings in the data folder of Media Tagger, and the token in the Windows Credential Manager. Uninstalling asks whether to delete them.%n%nDonations go to the payment services directly; Media Tagger never sees payment data.
de.PrivacyText=Der Medientagger läuft auf Ihrem PC. Seine Entwickler erhalten keine Daten von ihm: keine Telemetrie, keine Nutzungsstatistik, keine Absturzberichte, kein Konto bei den Entwicklern.%n%nWas wohin geht:%n%n- Ihr eigener Nextcloud-Server (den Sie eingerichtet haben): die Tags, die Beschreibungen (je Datei ein Satz dazu, was sie zeigt), die Texte aus Bildern und die Pfade der analysierten Dateien, gesendet mit dem Token, den Sie dort erstellt haben. Solange dieser Token keinen Namen hat, sendet der Medientagger außerdem den Namen dieses PCs (seinen Windows-Computernamen) als Namen des Tokens; Sie können ihn dort ändern. Die Server-App speichert sie je Benutzer in der Datenbank Ihrer Nextcloud und sendet nichts weiter. Die Fotos und Videos selbst sendet der Medientagger nicht; die synchronisiert Ihr Nextcloud-Client wie bisher.%n%n- Ollama auf diesem PC: die zu analysierenden Fotos und Videos. Der Medientagger spricht mit Ollama nur auf diesem PC (127.0.0.1); nichts verlässt ihn.%n%n- GitHub, solange die Update-Prüfung an ist: eine Minute nach dem Programmstart, wenn die letzte erfolgreiche Prüfung eine Woche oder länger zurückliegt, die letzte Prüfung fehlgeschlagen ist oder eine neuere Version gefunden hat, die noch nicht installiert ist. Jede Prüfung stellt eine Anfrage nach der neuesten Version des Medientaggers und, solange Ollama läuft, eine nach der von Ollama. Der Knopf Jetzt prüfen unter Einstellungen > Allgemein > Updates stellt sie jederzeit, auch bei ausgeschalteter Prüfung. GitHub sieht dabei Ihre IP-Adresse und die Programmversion, sonst nichts. Abschaltbar bei der Installation und jederzeit unter Einstellungen > Allgemein > Updates. Es gilt die Datenschutzerklärung von GitHub.%n%n- Nur wenn Sie einen Knopf drücken: die Liste beliebter Meme-Vorlagen von imgflip, der Ollama-Installer von GitHub, die KI-Modelle von Ollama, Seiten des Microsoft Store, die Anleitung und die Versionshinweise auf GitHub und die Spendenseite bei Ko-fi in Ihrem Browser. Diese Dienste sehen Ihre IP-Adresse; es gelten deren eigene Datenschutzerklärungen.%n%n- Nur wenn Sie ein Problem melden (Hilfe > Problem melden): Das Formular auf GitHub öffnet sich in Ihrem Browser, mit der Programmversion, der Windows-Version, der Grafikkarte und der Ollama-Version in seiner Adresse. Der Bericht, den das Programm vorher zeigt, enthält keine Fotos, Datei- oder Ordnernamen, Tags, Server-Adressen oder Zugangsdaten; GitHub erhält ihn nur, wenn Sie ihn in das Formular einfügen und absenden.%n%nAuf diesem PC bleiben: die Datenbank mit dem Analysestand und ihre Sicherungen, die Protokolle und die Einstellungen im Datenordner des Medientaggers sowie der Token in der Windows-Anmeldeinformationsverwaltung. Die Deinstallation fragt, ob sie gelöscht werden sollen.%n%nSpenden gehen direkt an die Zahlungsdienste; der Medientagger sieht keine Zahlungsdaten.
de.DeleteDataQuestion=Auch die lokalen Daten des Medientaggers auf diesem PC löschen?%n%nDas sind die Datenbank mit dem Analysestand und ihre Sicherungen, die Protokolle, die Einstellungen dieses PCs und der gespeicherte Token. Eine neue Installation analysiert dann alles neu.%n%nImmer erhalten bleiben: Einstellungen in einem Nextcloud-Ordner, Ollama und die KI-Modelle, die Tags in Nextcloud.

[Files]
Source: "{#AppFiles}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#FileListSource}"; DestDir: "{app}"; DestName: "{#FileList}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#DisplayName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"

[Run]
; The app's setup assistant opens by itself while the setup is incomplete (Ollama, models, token, folders).
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#DisplayName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Written by the app (setup page: chosen places), not by the installer.
Type: files; Name: "{app}\{#Pointer}"
Type: files; Name: "{app}\{#Pointer}.tmp"
; written by the installer, normally already deleted by the program at its first start
Type: files; Name: "{app}\{#Choices}"

[Code]
var
  OldFiles: TArrayOfString;
  PrivacyPage: TOutputMsgMemoWizardPage;
  UpdateCheckBox: TNewCheckBox;
  WasInstalled: Boolean;

{ Before anything is installed: is this an update over an existing installation of the same AppId? Then the page
  "Privacy" is skipped and no choice is written - the program keeps its setting. }
function InstalledBefore(): Boolean;
begin
  Result := RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#AppGuid}_is1');
end;

{ The page "Privacy" after the license: the notice (plain text, not RTF) and the switch of the update check. A silent
  installation takes the switch from /UpdateCheck=no (default: on). }
procedure InitializeWizard();
begin
  WasInstalled := InstalledBefore();
  PrivacyPage := CreateOutputMsgMemoPage(wpInfoBefore, CustomMessage('PrivacyCaption'), CustomMessage('PrivacyDescription'),
    CustomMessage('PrivacySubCaption'), '');
  PrivacyPage.RichEditViewer.Lines.Text := CustomMessage('PrivacyText');
  UpdateCheckBox := TNewCheckBox.Create(PrivacyPage);
  UpdateCheckBox.Parent := PrivacyPage.Surface;
  UpdateCheckBox.Caption := CustomMessage('UpdateCheckOption');
  UpdateCheckBox.Left := 0;
  UpdateCheckBox.Width := PrivacyPage.SurfaceWidth;
  UpdateCheckBox.Height := ScaleY(17);
  UpdateCheckBox.Top := PrivacyPage.SurfaceHeight - UpdateCheckBox.Height;
  PrivacyPage.RichEditViewer.Height := UpdateCheckBox.Top - PrivacyPage.RichEditViewer.Top - ScaleY(8);
  UpdateCheckBox.Checked := CompareText(ExpandConstant('{param:UpdateCheck|yes}'), 'no') <> 0;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = PrivacyPage.ID) and WasInstalled;
end;

{ A new installation hands the choice to the program; an update writes nothing. }
procedure SaveSetupChoices();
var
  Json, Path: String;
begin
  if WasInstalled then
  begin
    Log('Update over an existing installation: the update check keeps its setting');
    exit;
  end;
  if UpdateCheckBox.Checked then
    Json := '{"updateCheck": true}'
  else
    Json := '{"updateCheck": false}';
  Path := ExpandConstant('{app}\{#Choices}');
  if SaveStringToFile(Path, Json + #13#10, False) then
    Log('Choice of the page Privacy written: ' + Json)
  else
    Log('Could not write ' + Path);
end;

{ Ends a running Medientagger (it may hide in the notification area) and waits until its process is gone. }
function QuitRunningApp(): Boolean;
var
  Exe: String;
  Code: Integer;
begin
  Result := True;
  Exe := ExpandConstant('{app}\{#AppExe}');
  if not FileExists(Exe) then
    exit;
  if not Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Log('Could not start ' + Exe + ' --quit')
  else
  begin
    Log(Format('%s --quit ended with exit code %d', [Exe, Code]));
    Result := Code = 0;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  { the previous version's content list, read before the new one overwrites it }
  if not LoadStringsFromFile(ExpandConstant('{app}\{#FileList}'), OldFiles) then
    SetArrayLength(OldFiles, 0);
  if not QuitRunningApp() then
    Result := CustomMessage('StillRunning');
end;

function IsSafeRelativePath(const Rel: String): Boolean;
begin
  Result := (Rel <> '') and (Pos('..', Rel) = 0) and (Pos(':', Rel) = 0)
    and (Copy(Rel, 1, 1) <> '/') and (Copy(Rel, 1, 1) <> '\');
end;

function InList(const Rel: String; const List: TArrayOfString): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 0 to GetArrayLength(List) - 1 do
    if CompareText(Trim(List[I]), Rel) = 0 then
    begin
      Result := True;
      exit;
    end;
end;

{ Removes the files of the previous version that the new one no longer has - only names from the previous content list,
  never anything else in the program folder (the user's data folder may lie in it). }
procedure RemoveFilesOfPreviousVersion();
var
  NewFiles: TArrayOfString;
  I: Integer;
  Rel, Path, Dir, AppDir: String;
begin
  if GetArrayLength(OldFiles) = 0 then
    exit;
  if not LoadStringsFromFile(ExpandConstant('{app}\{#FileList}'), NewFiles) then
    exit;
  AppDir := ExpandConstant('{app}');
  for I := 0 to GetArrayLength(OldFiles) - 1 do
  begin
    Rel := Trim(OldFiles[I]);
    if not IsSafeRelativePath(Rel) or InList(Rel, NewFiles) then
      continue;
    StringChangeEx(Rel, '/', '\', True);
    Path := AppDir + '\' + Rel;
    if FileExists(Path) and DeleteFile(Path) then
    begin
      Log('Removed a file of the previous version: ' + Rel);
      Dir := ExtractFileDir(Path);
      while (CompareText(Dir, AppDir) <> 0) and RemoveDir(Dir) do
        Dir := ExtractFileDir(Dir);
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    RemoveFilesOfPreviousVersion();
    SaveSetupChoices();
  end;
end;

function InitializeUninstall(): Boolean;
begin
  Result := QuitRunningApp();
  if not Result then
    SuppressibleMsgBox(CustomMessage('StillRunning'), mbError, MB_OK, IDOK);
end;

{ Asks whether the local data goes too (default No; a silent uninstall keeps it unless /DeleteData=yes is given). }
function DeleteDataWanted(): Boolean;
begin
  if CompareText(ExpandConstant('{param:DeleteData|no}'), 'yes') = 0 then
    Result := True
  else
    Result := SuppressibleMsgBox(CustomMessage('DeleteDataQuestion'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Params: String;
  Code: Integer;
begin
  if CurUninstallStep <> usUninstall then
    exit;
  { the program's own part, before its files are removed: autostart entry, and on request local data + token }
  Params := '--uninstall';
  if DeleteDataWanted() then
    Params := Params + ' --delete-data';
  if Exec(ExpandConstant('{app}\{#AppExe}'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Log(Format('Medientagger %s ended with exit code %d', [Params, Code]))
  else
    Log('Could not start Medientagger ' + Params);
end;
