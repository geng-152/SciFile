
  #define InstallRoot "{localappdata}\Programs\SciFile"
  #define DesktopDir "{userdesktop}"
  #define StartDir "{userprograms}"

[Setup]
AppId={{5E8D331B-4707-4841-BF56-E884096393F0}
AppName=SciFile
AppVersion={#AppVersion}
AppVerName=SciFile {#AppVersion}
VersionInfoVersion={#WinVersion}
VersionInfoProductVersion={#WinVersion}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoProductName=SciFile
SetupIconFile=..\..\src\SciFile.App\Assets\Scifile.ico
DefaultDirName={#InstallRoot}
DisableDirPage=yes
UsePreviousAppDir=no
DisableProgramGroupPage=yes
AlwaysShowDirOnReadyPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.17763
AppMutex=Local\SciFile.Running
SetupMutex=Local\SciFile.Maintenance
CloseApplications=no
RestartApplications=no
UninstallDisplayIcon={app}\{code:BuildFolder}\SciFile.exe
UninstallDisplayName=SciFile
UninstallLogMode=append
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes
OutputBaseFilename=SciFile-{#AppVersion}-win-x64-Setup

[Languages]
Name: "zh_CN"; MessagesFile: "{#Chinese}"

[Messages]
SetupAppRunningError=请先保存工作并退出 SciFile，再继续安装。
UninstallAppRunningError=请先保存工作并退出 SciFile，再继续卸载。
ConfirmUninstall=确定卸载 SciFile 吗？%n%n项目、备份、项目列表和个人设置都会保留。

[Files]
Source: "{#Payload}\*"; DestDir: "{app}\{code:BuildFolder}"; Flags: ignoreversion recursesubdirs
Source: "{#Catalog}"; DestDir: "{tmp}"; Flags: deleteafterinstall; AfterInstall: VerifyPayload
; A required final file is only available after verification. This also forces an
; engine-level failure in silent installs where the wizard cannot be closed.
Source: "{tmp}\verified.sha256"; DestDir: "{app}\{code:BuildFolder}"; DestName: "payload.sha256"; Flags: external ignoreversion; ExternalSize: 65536

[Icons]
Name: "{#StartDir}\SciFile"; Filename: "{app}\{code:BuildFolder}\SciFile.exe"; WorkingDir: "{app}\{code:BuildFolder}"; Check: SwitchReady
Name: "{#DesktopDir}\SciFile"; Filename: "{app}\{code:BuildFolder}\SciFile.exe"; WorkingDir: "{app}\{code:BuildFolder}"; Check: SwitchReady

[INI]
Filename: "{app}\installation.ini"; Section: "SciFile"; Key: "Order"; String: "{#VersionOrder}"; Flags: uninsdeleteentry; Check: SwitchReady
Filename: "{app}\installation.ini"; Section: "SciFile"; Key: "Catalog"; String: "{#CatalogHash}"; Flags: uninsdeleteentry; Check: SwitchReady
Filename: "{app}\installation.ini"; Section: "SciFile"; Key: "Folder"; String: "{code:BuildFolder}"; Flags: uninsdeleteentry uninsdeletesectionifempty; Check: SwitchReady

[UninstallDelete]
Type: files; Name: "{app}\installation.ini"
Type: dirifempty; Name: "{app}"

[Code]
var
  Selected, Previous, PreviousHash: String;
  Verified, VerificationFailed: Boolean;

function GetFileAttributesW(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

function Redirected(Path: String): Boolean;
var
  Attr: Cardinal;
begin
  Attr := GetFileAttributesW(Path);
  Result := (Attr <> $FFFFFFFF) and ((Attr and $400) <> 0);
end;

function BuildFolder(Param: String): String;
var
  I: Integer;
begin
  if Selected = '' then begin
    I := 1;
    repeat
      Selected := 'Build-' + IntToStr(I);
      I := I + 1;
    until (Selected <> Previous) and not FileOrDirExists(ExpandConstant('{#InstallRoot}\') + Selected);
  end;
  Result := Selected;
end;

function ValidFolder(Name: String): Boolean;
var
  I: Integer;
begin
  I := StrToIntDef(Copy(Name, 7, 10), 0);
  Result := (I > 0) and (Name = 'Build-' + IntToStr(I));
end;

function HasContents(Path: String): Boolean;
var
  Item: TFindRec;
begin
  Result := False;
  if FindFirst(Path + '\*', Item) then
  try
    repeat
      if (Item.Name <> '.') and (Item.Name <> '..') then begin
        Result := True;
        Exit;
      end;
    until not FindNext(Item);
  finally
    FindClose(Item);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Root, Marker, Order, Probe: String;
  Free, Total: Int64;
begin
  Root := ExpandConstant('{#InstallRoot}');
  Marker := Root + '\installation.ini';
  Result := '请先保存工作并退出 SciFile。';
  if CheckForMutexes('Local\SciFile.Running') then Exit;
  Result := '安装位置不可用。请检查安装目录，勿使用链接或已有的项目文件夹。';
  if (CompareText(ExpandConstant('{app}'), Root) <> 0) or Redirected(Root) or
     Redirected(ExtractFileDir(Root)) or Redirected(Marker) or
     FileOrDirExists(Root + '\.scifile') then Exit;

  Previous := '';
  if FileExists(Marker) then begin
    Previous := GetIniString('SciFile', 'Folder', '', Marker);
    Order := GetIniString('SciFile', 'Order', '', Marker);
    PreviousHash := GetIniString('SciFile', 'Catalog', '', Marker);
    Result := '无法核对已安装的版本。请检查原安装目录。';
    if not ValidFolder(Previous) or (Length(Order) <> 23) or
       (Length(PreviousHash) <> 64) or Redirected(Root + '\' + Previous) then Exit;
    Result := '已安装更高版本的 SciFile，不能直接降级。';
    if CompareStr(Order, '{#VersionOrder}') > 0 then Exit;
  end else if DirExists(Root) and HasContents(Root) then Exit;

  Result := '安装磁盘空间不足，或无法读取剩余空间。';
  if not GetSpaceOnDisk64(ExtractFileDrive(Root) + '\', Free, Total) or
     (Free < {#RequiredBytes}) then Exit;
  Result := '无法写入程序目录，请检查 SciFile 安装位置的权限。';
  if not ForceDirectories(Root) then Exit;
  Probe := Root + '\' + BuildFolder('');
  if (Selected = Previous) or FileOrDirExists(Probe) or Redirected(Probe) then Exit;
  if not CreateDir(Probe) then Exit;
  if not RemoveDir(Probe) then Exit;
  Result := '';
end;

function IsPackagePath(Root, Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  if (Name = '') or (Name[1] = '\') or (Pos('..', Name) > 0) then Exit;
  for I := 1 to Length(Name) do begin
    if Pos(Name[I], 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_.\-') = 0 then Exit;
    if Name[I] = '\' then
      if Redirected(Root + Copy(Name, 1, I-1)) then Exit;
  end;
  Result := not Redirected(Root + Name);
end;

procedure CheckPayload;
var
  Lines: TArrayOfString;
  Root, Name: String;
  I: Integer;
begin
  Root := ExpandConstant('{app}\') + Selected + '\';
  if (CompareText(GetSHA256OfFile(ExpandConstant('{tmp}\payload.sha256')), '{#CatalogHash}') <> 0) or
     not LoadStringsFromFile(ExpandConstant('{tmp}\payload.sha256'), Lines) or (GetArrayLength(Lines) = 0) then
    RaiseException('无法读取安装文件清单。');
  for I := 0 to GetArrayLength(Lines)-1 do begin
    Name := Copy(Lines[I], 66, Length(Lines[I]));
    if not IsPackagePath(Root, Name) or
       (CompareText(GetSHA256OfFile(Root + Name), Copy(Lines[I], 1, 64)) <> 0) then
      RaiseException('安装文件校验失败，请重新获取完整安装包。');
  end;
  Log('SciFile payload verified: ' + IntToStr(GetArrayLength(Lines)));
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if VerificationFailed then begin
    Cancel := True;
    Confirm := False;
  end;
end;

procedure VerifyPayload;
begin
  // AfterInstall exceptions do not stop Setup. Request the installer's own rollback.
  try
    CheckPayload;
    if not RenameFile(ExpandConstant('{tmp}\payload.sha256'), ExpandConstant('{tmp}\verified.sha256')) then
      RaiseException('无法确认安装文件清单。');
    Verified := True;
  except
    Log('SciFile verification failed: ' + GetExceptionMessage);
    VerificationFailed := True;
    SuppressibleMsgBox('安装文件校验失败，已停止安装。请重新获取完整安装包。', mbError, MB_OK, IDOK);
    WizardForm.Close;
  end;
end;

function SwitchReady: Boolean;
begin
  Result := Verified and not VerificationFailed and
    FileExists(ExpandConstant('{app}\') + Selected + '\payload.sha256');
end;

function GetCustomSetupExitCode: Integer;
begin
  if SwitchReady then Result := 0 else Result := 10;
end;

// Only retire files whose location AND bytes still match the previous installation.
// Never recurse into directories or follow links, and leave unexpected files alone.
procedure RetirePrevious;
var
  Root, Catalog, Name, Parent: String;
  Lines: TArrayOfString;
  I: Integer;
begin
  if (Previous = '') or (Previous = Selected) then Exit;
  Root := ExpandConstant('{app}\') + Previous + '\';
  Catalog := Root + 'payload.sha256';
  if Redirected(RemoveBackslash(Root)) or Redirected(Catalog) or not FileExists(Catalog) then Exit;
  if (CompareText(GetSHA256OfFile(Catalog), PreviousHash) <> 0) or
     not LoadStringsFromFile(Catalog, Lines) then Exit;
  for I := 0 to GetArrayLength(Lines)-1 do begin
    Name := Copy(Lines[I], 66, Length(Lines[I]));
    if IsPackagePath(Root, Name) and FileExists(Root + Name) and
       (CompareText(GetSHA256OfFile(Root + Name), Copy(Lines[I], 1, 64)) = 0) then begin
      DeleteFile(Root + Name);
      Parent := ExtractFileDir(Root + Name);
      while Length(Parent) > Length(Root) do begin
        if not RemoveDir(Parent) then Break;
        Parent := ExtractFileDir(Parent);
      end;
    end;
  end;
  DeleteFile(Catalog);
  RemoveDir(RemoveBackslash(Root));
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssDone) and SwitchReady and
     (GetIniString('SciFile', 'Folder', '', ExpandConstant('{app}\installation.ini')) = Selected) then
    try
      RetirePrevious;
    except
      Log('Old installation retained: ' + GetExceptionMessage);
    end;
end;

function InitializeUninstall: Boolean;
begin
  Result := False;
  if CheckForMutexes('Local\SciFile.Maintenance') then Exit;
  CreateMutex('Local\SciFile.Maintenance');
  if CheckForMutexes('Local\SciFile.Running') then begin
    SuppressibleMsgBox('请先保存工作并退出 SciFile。', mbError, MB_OK, IDOK);
    Exit;
  end;
  Result := True;
end;
