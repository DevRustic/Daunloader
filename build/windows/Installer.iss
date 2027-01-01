#ifdef ReviewChannel
#define ProfileName "Daunloader-Review"
#else
#define ProfileName "Daunloader"
#endif

[Setup]
AppId=Daunloader
AppName=Daunloader
AppPublisher=Rustic
SetupIconFile=..\..\src\Daunloader.Desktop\Assets\Daunloader.ico
AppVersion={#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoCompany=Rustic
SetupArchitecture=x64
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\Daunloader
DisableDirPage=no
UsePreviousAppDir=yes
UsePreviousTasks=yes
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\Daunloader.exe
OutputBaseFilename=Daunloader-{#AppVersion}-Setup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts"; Flags: unchecked
Name: "startmenu"; Description: "Add Daunloader to the Start menu"; GroupDescription: "Shortcuts"

[InstallDelete]
Type: files; Name: "{app}\Daunloader.PluginHost.exe"; Check: IsUpdate
Type: files; Name: "{app}\Daunloader.PluginHost.runtimeconfig.json"; Check: IsUpdate
Type: files; Name: "{app}\Daunloader.PluginHost.deps.json"; Check: IsUpdate
Type: files; Name: "{app}\Microsoft.Web.WebView2.Core.xml"; Check: IsUpdate

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userdesktop}\Daunloader"; Filename: "{app}\Daunloader.exe"; Tasks: desktopicon
Name: "{userprograms}\Daunloader"; Filename: "{app}\Daunloader.exe"; Tasks: startmenu

#ifdef ReviewChannel
[Registry]
Root: HKCU; Subkey: "Software\Daunloader"; ValueType: string; ValueName: "ReleaseDirectory"; ValueData: "{src}\feed"; Check: not IsUpdate; Flags: uninsdeletevalue uninsdeletekeyifempty
#endif

[Run]
Filename: "{app}\Daunloader.exe"; Description: "Launch Daunloader"; Flags: nowait postinstall skipifsilent; Check: not IsUpdate
Filename: "{app}\Daunloader.exe"; Flags: nowait; Check: IsUpdate

[UninstallDelete]
Type: files; Name: "{app}\Updates\Daunloader-{#AppVersion}-Setup.exe"
Type: dirifempty; Name: "{app}\Updates"

[Code]
function IsUpdate: Boolean;
begin
  Result := ExpandConstant('{param:UPDATE|0}') = '1';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Data, Target: String;
  Attempts: Integer;
begin
  Result := '';
  Data := AddBackslash(ExpandFileName(ExpandConstant('{localappdata}\Daunloader')));
  Target := AddBackslash(ExpandFileName(ExpandConstant('{app}')));
  if Pos(Lowercase(Data), Lowercase(Target)) = 1 then
  begin
    Result := 'Choose a folder outside the Daunloader settings folder.';
    exit;
  end;
  for Attempts := 1 to 50 do
  begin
    if not CheckForMutexes('Daunloader.App') then exit;
    Sleep(100);
  end;
  Result := 'Close Daunloader and try again.';
end;

var
  RemoveProfile: Boolean;

function GetFileAttributes(const FileName: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function InitializeUninstall: Boolean;
var
  Attempt, Choice: Integer;
begin
  RemoveProfile := False;
  Result := False;
  for Attempt := 1 to 80 do
  begin
    if not CheckForMutexes('Daunloader.App') then break;
    Sleep(100);
  end;
  if CheckForMutexes('Daunloader.App') then
  begin
    if not UninstallSilent then
      MsgBox('Daunloader is still running. Close the app and try again.', mbError, MB_OK);
    exit;
  end;
  if not UninstallSilent then
  begin
    Choice := TaskDialogMsgBox('What should happen to your Daunloader data?',
      'Choose what to do with your settings, plugins and download history.',
      mbConfirmation, MB_YESNOCANCEL, ['Keep my data', 'Delete settings, plugins and history'], 0);
    if (Choice <> IDYES) and (Choice <> IDNO) then exit;
    RemoveProfile := Choice = IDNO;
  end;
  Result := True;
end;

function CredEnumerate(Filter: String; Flags: Cardinal; var Count: Cardinal; var List: NativeUInt): Boolean;
  external 'CredEnumerateW@advapi32.dll stdcall';
function CredDelete(Target: NativeUInt; Kind, Flags: Cardinal): Boolean;
  external 'CredDeleteW@advapi32.dll stdcall';
procedure CredFree(List: NativeUInt);
  external 'CredFree@advapi32.dll stdcall';
procedure CopyPointer(var Value: NativeUInt; Source, Size: NativeUInt);
  external 'RtlMoveMemory@kernel32.dll stdcall';

function ClearPluginCredentials: Boolean;
var
  List, Item, Target: NativeUInt;
  Count, I: Cardinal;
begin
  Result := True;
  if not CredEnumerate('{#ProfileName}/*', 0, Count, List) then
  begin
    Result := DLLGetLastError = 1168;
    exit;
  end;
  try
    I := 0;
    while I < Count do
    begin
      CopyPointer(Item, List + I * SizeOf(Item), SizeOf(Item));
      { CREDENTIALW.TargetName follows two DWORDs. Only delete generic credentials. }
      CopyPointer(Target, Item + 8, SizeOf(Target));
      if not CredDelete(Target, 1, 0) then
        if DLLGetLastError <> 1168 then Result := False;
      I := I + 1;
    end;
  finally
    CredFree(List);
  end;
end;

function IsReceipt(Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  if (Length(Name) <> 72) or (Copy(Name, 65, 8) <> '.receipt') then exit;
  for I := 1 to 64 do
    if Pos(Name[I], '0123456789ABCDEF') = 0 then exit;
  Result := True;
end;

procedure RemovePluginData(Dir: String; Cache: Boolean; var Success: Boolean);
var
  Found: TFindRec;
  Name: String;
  Owned: Boolean;
begin
  if not DirExists(Dir) or ((GetFileAttributes(RemoveBackslash(Dir)) and $400) <> 0) then exit;
  if FindFirst(Dir + '*', Found) then
  try
    repeat
      Name := Found.Name;
      if Cache then
        Owned := (Pos('org.daunloader.', Name) = 1) and (ExtractFileExt(Name) = '.zip') and (Pos('-', Name) > 0)
      else
        Owned := IsReceipt(Name) or ((Length(Name) > 14) and (Copy(Name, Length(Name) - 13, 14) = '.settings.json'));
      if Owned and ((Found.Attributes and $410) = 0) then
        Success := DeleteFile(Dir + Name) and Success;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
  RemoveDir(RemoveBackslash(Dir));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Root, Plugins, FilePath: String;
  Found: TFindRec;
  Success: Boolean;
begin
  if CurUninstallStep <> usPostUninstall then exit;
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Daunloader', FilePath)
    and (CompareText(FilePath, ExpandConstant('"{app}\Daunloader.exe"')) = 0) then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Daunloader');
  if not RemoveProfile then exit;
  Root := ExpandConstant('{localappdata}\{#ProfileName}\');
  Plugins := Root + 'plugins\';
  if CheckForMutexes('Daunloader.App') then exit;
  Success := ClearPluginCredentials;
  if DirExists(Root) and ((GetFileAttributes(RemoveBackslash(Root)) and $400) = 0)
    and not CheckForMutexes('Daunloader.App') then
  begin
    if FileExists(Root + 'update.pending') then
      Success := DeleteFile(Root + 'update.pending') and Success;
    if DirExists(Root + 'logs') and ((GetFileAttributes(Root + 'logs') and $400) = 0) then
    begin
      if FileExists(Root + 'logs\events.log') then
        Success := DeleteFile(Root + 'logs\events.log') and Success;
      if FileExists(Root + 'logs\events.log.1') then
        Success := DeleteFile(Root + 'logs\events.log.1') and Success;
      RemoveDir(Root + 'logs');
    end;
    if FileExists(Root + 'settings.json') then
      Success := DeleteFile(Root + 'settings.json') and Success;
    if FileExists(Root + 'state.db') then
      Success := DeleteFile(Root + 'state.db') and Success;
    if FileExists(Root + 'state.db-wal') then
      Success := DeleteFile(Root + 'state.db-wal') and Success;
    if FileExists(Root + 'state.db-shm') then
      Success := DeleteFile(Root + 'state.db-shm') and Success;
    if FileExists(Root + 'state.db-journal') then
      Success := DeleteFile(Root + 'state.db-journal') and Success;
    if DirExists(Plugins) and ((GetFileAttributes(RemoveBackslash(Plugins)) and $400) = 0) then
    begin
      if FindFirst(Plugins + '*.zip', Found) then
      try
        repeat
          if (Length(Found.Name) = 68) and ((Found.Attributes and $410) = 0) then
          begin
            FilePath := Plugins + Found.Name;
            try
              if CompareText(Found.Name, GetSHA256OfFile(FilePath) + '.zip') = 0 then
                Success := DeleteFile(FilePath) and Success;
            except
              Success := False;
            end;
          end;
        until not FindNext(Found);
      finally
        FindClose(Found);
      end;
      RemovePluginData(Plugins, False, Success);
    end;
    RemovePluginData(Root + 'cache\', True, Success);
    RemoveDir(RemoveBackslash(Root));
  end
  else if DirExists(Root) then Success := False;
  if not Success then
    MsgBox('Some Daunloader data could not be removed. Check ' + Root, mbError, MB_OK);
end;
