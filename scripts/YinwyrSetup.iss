#ifndef AppVersion
  #error AppVersion is required
#endif
#ifndef PublishDir
  #error PublishDir is required
#endif
#ifndef InstallerOut
  #error InstallerOut is required
#endif
#ifdef InstallerFixture
  #define AppName "YINWYR installer test"
  #define DataFolder "YINWYR-InstallerFixture"
#else
  #define AppName "YINWYR"
  #define DataFolder "YINWYR"
#endif

[Setup]
AppId=DarkOrbitWeaver.{#DataFolder}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=DarkOrbitWeaver
DefaultDirName={localappdata}\Programs\{#DataFolder}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
WizardStyle=modern dynamic
SetupIconFile=..\src\Yinwyr\Assets\app.ico
UninstallDisplayIcon={app}\Yinwyr.Desktop.exe
AppMutex=Local\YINWYR.Running
RestartApplications=no
OutputDir={#InstallerOut}
OutputBaseFilename=YINWYR-{#AppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,*.dbg"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\{#AppName}"; Filename: "{app}\Yinwyr.Desktop.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\Yinwyr.Desktop.exe"; Description: "Open YINWYR"; Flags: postinstall nowait skipifsilent unchecked

[Code]
const
  ReparsePoint = $400;
  DirectoryAttribute = $10;
  InvalidAttributes = $FFFFFFFF;

var
  RemoveVault, RemovePreferences: Boolean;

function GetFileAttributes(Path: string): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function IsReparsePoint(Attributes: LongWord): Boolean;
begin
  Result := (Attributes <> InvalidAttributes) and ((Attributes and ReparsePoint) <> 0);
end;

function RemoveAppData(const Path: string; KeepAccount: Boolean): Boolean;
var
  Entry: TFindRec;
  Child: string;
  Attr: LongWord;
  EnumerationError: Integer;
begin
  Attr := GetFileAttributes(Path);
  if Attr = InvalidAttributes then
  begin
    EnumerationError := DLLGetLastError;
    Result := (EnumerationError = 2) or (EnumerationError = 3);
    Exit;
  end;
  Result := False;
  if IsReparsePoint(Attr) then Exit;
  if (Attr and DirectoryAttribute) = 0 then
  begin
    Result := DeleteFile(Path);
    Exit;
  end;

  Result := True;
  if FindFirst(AddBackslash(Path) + '*', Entry) then
  begin
    try
      repeat
        if (Entry.Name <> '.') and (Entry.Name <> '..') and
           (not KeepAccount or (CompareText(Entry.Name, 'account') <> 0)) then
        begin
          Child := AddBackslash(Path) + Entry.Name;
          if not RemoveAppData(Child, False) then Result := False;
        end;
      until not FindNext(Entry);
    finally
      FindClose(Entry);
    end;
  end;
  if Result and not KeepAccount then Result := RemoveDir(Path);
end;

function InitializeUninstall: Boolean;
var
  Options: TSetupForm;
  Heading: TNewStaticText;
  Vault, Preferences: TNewCheckBox;
  Confirm, Cancel: TNewButton;
begin
  Result := True;
  if UninstallSilent then
  begin
#ifdef InstallerFixture
    RemoveVault := ExpandConstant('{param:TESTVAULT|0}') = '1';
    RemovePreferences := ExpandConstant('{param:TESTPREFS|0}') = '1';
#endif
    Exit;
  end;
  Options := CreateCustomForm(420, 166, False, False);
  try
    Options.Caption := 'Uninstall YINWYR';
    Options.Position := poScreenCenter;
    Heading := TNewStaticText.Create(Options);
    Heading.Parent := Options;
    Heading.SetBounds(ScaleX(22), ScaleY(20), ScaleX(374), ScaleY(19));
    Heading.Caption := 'Choose what to remove from this PC.';
    Vault := TNewCheckBox.Create(Options);
    Vault.Parent := Options;
    Vault.SetBounds(ScaleX(22), ScaleY(53), ScaleX(374), ScaleY(24));
    Vault.Caption := 'Delete local vault, messages and files';
    Vault.Checked := True;
    Preferences := TNewCheckBox.Create(Options);
    Preferences.Parent := Options;
    Preferences.SetBounds(ScaleX(22), ScaleY(82), ScaleX(374), ScaleY(24));
    Preferences.Caption := 'Remove app settings and caches';
    Preferences.Checked := True;
    Confirm := TNewButton.Create(Options);
    Confirm.Parent := Options;
    Confirm.SetBounds(ScaleX(194), ScaleY(125), ScaleX(96), ScaleY(25));
    Confirm.Caption := 'Uninstall';
    Confirm.ModalResult := mrOk;
    Cancel := TNewButton.Create(Options);
    Cancel.Parent := Options;
    Cancel.SetBounds(ScaleX(300), ScaleY(125), ScaleX(96), ScaleY(25));
    Cancel.Caption := 'Cancel';
    Cancel.ModalResult := mrCancel;
    Cancel.Cancel := True;
    Cancel.Default := True;
    Options.ActiveControl := Cancel;
    Result := Options.ShowModal = mrOk;
    RemoveVault := Vault.Checked;
    RemovePreferences := Preferences.Checked;
  finally
    Options.Free;
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var
  Root: string;
  Attr: LongWord;
  Clean: Boolean;
begin
  if (Step <> usUninstall) or (not RemoveVault and not RemovePreferences) then Exit;
  Root := ExpandFileName(ExpandConstant('{localappdata}\{#DataFolder}'));
  Attr := GetFileAttributes(Root);
  if IsReparsePoint(Attr) or CheckForMutexes('Local\YINWYR.Running') then
    RaiseException('Couldn''t safely remove YINWYR data. Close YINWYR and check the app data folder.');
  if RemovePreferences then
    Clean := RemoveAppData(Root, not RemoveVault)
  else
    Clean := RemoveAppData(AddBackslash(Root) + 'account', False);
  if not Clean then
    RaiseException('Some YINWYR data could not be removed. Check the app data folder and try again.');
end;
