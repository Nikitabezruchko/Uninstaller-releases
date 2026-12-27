; F-090 (ADR-017). Built by installer\build.ps1, which passes /DAppVersion and /DPublishDir.
; The uninstaller removes only what is recorded here: no masks and no cleanup sections (SAFETY S-03, S-12, S-13).
#ifndef AppVersion
  #error AppVersion is not defined: build with installer\build.ps1
#endif
#ifndef PublishDir
  #error PublishDir is not defined: build with installer\build.ps1
#endif

[Setup]
; "{{" escapes the brace in [Setup] only.
AppId={{C3A9F1D6-7E24-4B8A-9F5C-2A6D8E1B4C70}
AppName=Uninstaller
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
UninstallDisplayName=Uninstaller
UninstallDisplayIcon={app}\Uninstaller.App.exe
SetupIconFile=..\src\Uninstaller.App\Assets\app.ico
OutputBaseFilename=Uninstaller-setup-{#AppVersion}
DefaultDirName={commonpf64}\Uninstaller
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0
CloseApplications=no
RestartApplications=no
; ADR-017 p.4: the started application must behave as a normal start.
RedirectionGuard=no
ShowLanguageDialog=auto
WizardStyle=modern
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "uk"; MessagesFile: "compiler:Languages\Ukrainian.isl"

[CustomMessages]
en.CloseApp=Close Uninstaller to continue. Waiting up to 30 seconds...
ru.CloseApp=Закройте Uninstaller, чтобы продолжить. Ожидание до 30 секунд...
de.CloseApp=Schließen Sie Uninstaller, um fortzufahren. Es wird bis zu 30 Sekunden gewartet...
es.CloseApp=Cierre Uninstaller para continuar. Se esperará hasta 30 segundos...
fr.CloseApp=Fermez Uninstaller pour continuer. Attente de 30 secondes au maximum...
uk.CloseApp=Закрийте Uninstaller, щоб продовжити. Очікування до 30 секунд...
en.CloseAppUninstall=Close Uninstaller, then press OK.
ru.CloseAppUninstall=Закройте приложение Uninstaller и нажмите «ОК».
de.CloseAppUninstall=Schließen Sie Uninstaller und klicken Sie dann auf OK.
es.CloseAppUninstall=Cierre Uninstaller y pulse Aceptar.
fr.CloseAppUninstall=Fermez Uninstaller, puis cliquez sur OK.
uk.CloseAppUninstall=Закрийте Uninstaller і натисніть «OK».
en.StillRunning=Uninstaller is still running. Nothing was changed: close it and try again.
ru.StillRunning=Uninstaller всё ещё запущен. Ничего не изменено: закройте его и повторите.
de.StillRunning=Uninstaller läuft noch. Nichts wurde geändert: Schließen Sie es und versuchen Sie es erneut.
es.StillRunning=Uninstaller sigue en ejecución. No se ha cambiado nada: ciérrelo e inténtelo de nuevo.
fr.StillRunning=Uninstaller est encore en cours d'exécution. Rien n'a été modifié : fermez-le et réessayez.
uk.StillRunning=Uninstaller усе ще запущено. Нічого не змінено: закрийте його та повторіть спробу.
en.WrongFolder=Uninstaller can only be installed into the Program Files folder. Nothing was changed.
ru.WrongFolder=Uninstaller устанавливается только в папку Program Files. Ничего не изменено.
de.WrongFolder=Uninstaller kann nur im Ordner „Programme“ (Program Files) installiert werden. Nichts wurde geändert.
es.WrongFolder=Uninstaller solo se puede instalar en la carpeta Archivos de programa. No se ha cambiado nada.
fr.WrongFolder=Uninstaller ne peut être installé que dans le dossier Program Files. Rien n'a été modifié.
uk.WrongFolder=Uninstaller установлюється лише в папку Program Files. Нічого не змінено.
en.NewerInstalled=A newer version (%1) is already installed. Nothing was changed.
ru.NewerInstalled=Уже установлена более новая версия (%1). Ничего не изменено.
de.NewerInstalled=Eine neuere Version (%1) ist bereits installiert. Nichts wurde geändert.
es.NewerInstalled=Ya hay instalada una versión más reciente (%1). No se ha cambiado nada.
fr.NewerInstalled=Une version plus récente (%1) est déjà installée. Rien n'a été modifié.
uk.NewerInstalled=Уже встановлено новішу версію (%1). Нічого не змінено.
en.UnknownVersion=The version of the installed copy of Uninstaller could not be determined. Nothing was changed: remove it through "Apps" in Windows settings and try again.
ru.UnknownVersion=Не удалось определить версию установленной копии Uninstaller. Ничего не изменено: удалите её через «Приложения» в параметрах Windows и повторите.
de.UnknownVersion=Die Version der installierten Kopie von Uninstaller konnte nicht ermittelt werden. Nichts wurde geändert: Entfernen Sie sie über „Apps“ in den Windows-Einstellungen und versuchen Sie es erneut.
es.UnknownVersion=No se ha podido determinar la versión de la copia instalada de Uninstaller. No se ha cambiado nada: elimínela en «Aplicaciones», en la configuración de Windows, e inténtelo de nuevo.
fr.UnknownVersion=La version de la copie installée d'Uninstaller n'a pas pu être déterminée. Rien n'a été modifié : supprimez-la via « Applications » dans les paramètres Windows et réessayez.
uk.UnknownVersion=Не вдалося визначити версію встановленої копії Uninstaller. Нічого не змінено: видаліть її через «Програми» в параметрах Windows і повторіть спробу.
en.ForeignFile=%1 already exists and was not installed by Uninstaller. Nothing was changed: move or delete it and try again.
ru.ForeignFile=Уже существует %1, и он не установлен программой Uninstaller. Ничего не изменено: переместите или удалите его и повторите.
de.ForeignFile=%1 existiert bereits und wurde nicht von Uninstaller installiert. Nichts wurde geändert: Verschieben oder löschen Sie es und versuchen Sie es erneut.
es.ForeignFile=%1 ya existe y no lo ha instalado Uninstaller. No se ha cambiado nada: muévalo o elimínelo e inténtelo de nuevo.
fr.ForeignFile=%1 existe déjà et n'a pas été installé par Uninstaller. Rien n'a été modifié : déplacez-le ou supprimez-le et réessayez.
uk.ForeignFile=%1 уже існує, і його встановив не Uninstaller. Нічого не змінено: перемістіть або видаліть його та повторіть спробу.
en.DataKept=Your data was kept:%n%n%1 (settings and journal)%n$UninstallerQuarantine folders in the roots of the drives (quarantine)%nand your own quarantine folder, if you set one in the settings.
ru.DataKept=Ваши данные сохранены:%n%n%1 (настройки и журнал)%nпапки $UninstallerQuarantine в корне дисков (карантин)%nи ваша папка карантина, если вы задали её в настройках.
de.DataKept=Ihre Daten wurden behalten:%n%n%1 (Einstellungen und Journal)%n$UninstallerQuarantine-Ordner im Stammverzeichnis der Laufwerke (Quarantäne)%nund Ihr eigener Quarantäneordner, falls Sie einen in den Einstellungen festgelegt haben.
es.DataKept=Sus datos se han conservado:%n%n%1 (ajustes y diario)%nlas carpetas $UninstallerQuarantine en la raíz de las unidades (cuarentena)%ny su propia carpeta de cuarentena, si la indicó en los ajustes.
fr.DataKept=Vos données ont été conservées :%n%n%1 (paramètres et journal)%nles dossiers $UninstallerQuarantine à la racine des lecteurs (quarantaine)%net votre propre dossier de quarantaine, si vous en avez défini un dans les paramètres.
uk.DataKept=Ваші дані збережено:%n%n%1 (налаштування та журнал)%nпапки $UninstallerQuarantine у корені дисків (карантин)%nта вашу папку карантину, якщо ви задали її в налаштуваннях.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\Uninstaller.App.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\D3DCompiler_47_cor3.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\PenImc_cor3.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\PresentationNative_cor3.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\vcruntime140_cor3.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\wpfgfx_cor3.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Uninstaller"; Filename: "{app}\Uninstaller.App.exe"
Name: "{autodesktop}\Uninstaller"; Filename: "{app}\Uninstaller.App.exe"; Tasks: desktopicon

[Run]
; runascurrentuser: without it "postinstall" starts as the original user and requireAdministrator fails with error 740.
Filename: "{app}\Uninstaller.App.exe"; Description: "{cm:LaunchProgram,Uninstaller}"; Flags: nowait postinstall skipifsilent runascurrentuser
; F-081 FR-6: the update started by the application opens it again. The gate goes first, otherwise the application would exit.
Filename: "{app}\Uninstaller.App.exe"; Flags: nowait skipifnotsilent runascurrentuser; Check: RelaunchRequested; BeforeInstall: ReleaseGate

[UninstallRun]
; F-090 FR-8: the application removes its own two HKCU keys; the registry links are not followed (S-13).
Filename: "{app}\Uninstaller.App.exe"; Parameters: "--unregister-shell"; Flags: runhidden waituntilterminated skipifdoesntexist; RunOnceId: "UnregisterShell"

[Code]
const
  // Single braces here: [Code] strings are not constants.
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{C3A9F1D6-7E24-4B8A-9F5C-2A6D8E1B4C70}_is1';
  MutexName = 'Global\Uninstaller.SingleInstance.6F1D2C3A-8B54-4E7A-9C21-5D0E7A3B9F14';
  ErrorAlreadyExists = 183;
  GenericWrite = $40000000;
  OpenExisting = 3;
  PollMs = 250;
  MaxPolls = 120; // 30 s

var
  // Held from a successful gate on, so that an application started meanwhile exits by itself.
  GateHandle: NativeInt;
  ClosePage: TOutputProgressWizardPage;

function CreateMutexW(lpMutexAttributes: NativeInt; bInitialOwner: BOOL; lpName: String): NativeInt;
  external 'CreateMutexW@kernel32.dll stdcall';
function CreateFileW(lpFileName: String; dwDesiredAccess, dwShareMode: DWORD; lpSecurityAttributes: NativeInt;
  dwCreationDisposition, dwFlagsAndAttributes: DWORD; hTemplateFile: NativeInt): NativeInt;
  external 'CreateFileW@kernel32.dll stdcall';
function CloseHandle(hObject: NativeInt): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

// The mutex goes before the process ends, and a second instance showing its message holds none: the exe must be writable too.
function AppExeIsFree: Boolean;
var
  Path: String;
  Handle: NativeInt;
begin
  Path := ExpandConstant('{app}\Uninstaller.App.exe');
  Result := not FileExists(Path);
  if not Result then
  begin
    Handle := CreateFileW(Path, GenericWrite, 0, 0, OpenExisting, 0, 0);
    Result := Handle <> -1;
    if Result then
      CloseHandle(Handle);
  end;
end;

// One poll. No process is ever terminated.
function TryAcquireGate: Boolean;
var
  Handle: NativeInt;
  LastError: Integer;
begin
  Result := GateHandle <> 0;
  if Result then
    exit;

  Handle := CreateMutexW(0, False, MutexName);
  LastError := DLLGetLastError;
  if Handle = 0 then
    exit;

  if (LastError <> ErrorAlreadyExists) and AppExeIsFree then
  begin
    GateHandle := Handle;
    Result := True;
  end
  else
    CloseHandle(Handle);
end;

function InitializeSetup: Boolean;
var
  Installed: String;
  InstalledVersion, OwnVersion: Int64;
begin
  Result := True;
  if not RegQueryStringValue(HKLM64, UninstallKey, 'DisplayVersion', Installed) then
    exit;

  // A version that cannot be read is refused like a newer one, with its own text (F-090 FR-5).
  if not (StrToVersion(Installed, InstalledVersion) and StrToVersion('{#AppVersion}', OwnVersion)) then
  begin
    Result := False;
    SuppressibleMsgBox(CustomMessage('UnknownVersion'), mbError, MB_OK, IDOK);
  end
  else if ComparePackedVersion(InstalledVersion, OwnVersion) > 0 then
  begin
    Result := False;
    SuppressibleMsgBox(FmtMessage(CustomMessage('NewerInstalled'), [Installed]), mbError, MB_OK, IDOK);
  end;
end;

procedure InitializeWizard;
begin
  ClosePage := CreateOutputProgressPage('Uninstaller', '');
end;

// A shortcut of ours leads to our exe: made by this installer earlier, whatever the tasks were then. Reading changes nothing.
// A 32-bit process may get the Program Files (x86) form of a 64-bit target, so both forms are accepted.
function IsForeignShortcut(Path: String): Boolean;
var
  Shell, Link: Variant;
  Target: String;
begin
  Result := False;
  if not FileExists(Path) then
    exit;

  try
    Shell := CreateOleObject('WScript.Shell');
    Link := Shell.CreateShortcut(Path);
    Target := Link.TargetPath;
    Result := (CompareText(Target, ExpandConstant('{commonpf64}\Uninstaller\Uninstaller.App.exe')) <> 0)
      and (CompareText(Target, ExpandConstant('{commonpf32}\Uninstaller\Uninstaller.App.exe')) <> 0);
  except
    // The target cannot be read: only an existing installation vouches for the shortcut.
    Result := not RegKeyExists(HKLM64, UninstallKey);
  end;
end;

// The installation must not overwrite, and a later uninstall delete, what somebody else put under our names (S-03).
function ForeignFile: String;
var
  Paths: array of String;
  Index: Integer;
begin
  Result := ExpandConstant('{commonprograms}\Uninstaller.lnk');
  if IsForeignShortcut(Result) then
    exit;

  // The desktop shortcut is touched only when its task is selected.
  Result := ExpandConstant('{commondesktop}\Uninstaller.lnk');
  if WizardIsTaskSelected('desktopicon') and IsForeignShortcut(Result) then
    exit;

  // The files of {app} belong to an existing installation.
  Result := '';
  if RegKeyExists(HKLM64, UninstallKey) then
    exit;

  Paths := [
    ExpandConstant('{app}\Uninstaller.App.exe'),
    ExpandConstant('{app}\D3DCompiler_47_cor3.dll'),
    ExpandConstant('{app}\PenImc_cor3.dll'),
    ExpandConstant('{app}\PresentationNative_cor3.dll'),
    ExpandConstant('{app}\vcruntime140_cor3.dll'),
    ExpandConstant('{app}\wpfgfx_cor3.dll'),
    ExpandConstant('{app}\THIRD-PARTY-NOTICES.txt')];
  for Index := 0 to GetArrayLength(Paths) - 1 do
    if FileExists(Paths[Index]) then
    begin
      Result := Paths[Index];
      exit;
    end;
end;

// Every refusal here comes before the first change; in a silent run it gives a non-zero exit code.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Attempt: Integer;
  Free: Boolean;
  Foreign: String;
begin
  Result := '';

  // /DIR= and /LOADINF= must not move the elevated application out of Program Files.
  if CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')), ExpandConstant('{commonpf64}\Uninstaller')) <> 0 then
  begin
    Result := CustomMessage('WrongFolder');
    exit;
  end;

  Foreign := ForeignFile;
  if Foreign <> '' then
  begin
    Result := FmtMessage(CustomMessage('ForeignFile'), [Foreign]);
    exit;
  end;

  if TryAcquireGate then
    exit;

  Free := False;
  Attempt := 0;
  ClosePage.SetText(CustomMessage('CloseApp'), '');
  ClosePage.Show;
  try
    while (not Free) and (Attempt < MaxPolls) do
    begin
      Attempt := Attempt + 1;
      ClosePage.SetProgress(Attempt, MaxPolls);
      Sleep(PollMs);
      Free := TryAcquireGate;
    end;
  finally
    ClosePage.Hide;
  end;

  if not Free then
    Result := CustomMessage('StillRunning');
end;

procedure ReleaseGate;
begin
  if GateHandle <> 0 then
  begin
    CloseHandle(GateHandle);
    GateHandle := 0;
  end;
end;

function RelaunchRequested: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

// Released before the last page, otherwise [Run] could not start the application.
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    ReleaseGate;
end;

function InitializeUninstall: Boolean;
var
  Attempt: Integer;
begin
  Result := TryAcquireGate;
  if Result then
    exit;

  if not UninstallSilent then
    if MsgBox(CustomMessage('CloseAppUninstall'), mbInformation, MB_OKCANCEL) <> IDOK then
      exit;

  Attempt := 0;
  while (not Result) and (Attempt < MaxPolls) do
  begin
    Attempt := Attempt + 1;
    Sleep(PollMs);
    Result := TryAcquireGate;
  end;

  if (not Result) and (not UninstallSilent) then
    MsgBox(CustomMessage('StillRunning'), mbError, MB_OK);
end;

// The data folder and the quarantine are never touched; the user is only told where they are (F-090 FR-8).
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
    MsgBox(FmtMessage(CustomMessage('DataKept'), [ExpandConstant('{commonappdata}\Uninstaller')]), mbInformation, MB_OK);
end;
