Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"

!ifndef PRODUCT_VERSION
  !error "Build using scripts/Build-Installer.ps1"
!endif
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\SaruTerm"
!define PRODUCT_ID "SaruTerm-Local-Install-v1"
Name "SaruTerm ${PRODUCT_VERSION}"
OutFile "${OUTPUT_FILE}"
InstallDir "$LOCALAPPDATA\Programs\SaruTerm"
InstallDirRegKey HKCU "Software\SaruTerm" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID zlib
SetOverwrite on
BrandingText "SaruTerm"
VIProductVersion "${PRODUCT_VERSION}.0"
VIAddVersionKey /LANG=1041 "ProductName" "SaruTerm"
VIAddVersionKey /LANG=1041 "FileDescription" "SaruTerm Windows x64 セットアップ"
VIAddVersionKey /LANG=1041 "FileVersion" "${PRODUCT_VERSION}"
VIAddVersionKey /LANG=1041 "LegalCopyright" "SaruTerm"

!define MUI_ABORTWARNING
!define MUI_ICON "../src/SaruTerm/SaruTerm.ico"
!define MUI_UNICON "../src/SaruTerm/SaruTerm.ico"
!define MUI_WELCOMEPAGE_TEXT "SaruTerm を現在のユーザー用にインストールします。$\r$\n$\r$\nMCP サーバーも同梱しています。Codex の設定は変更しません。$\r$\n$\r$\n更新する場合は、すべての SaruTerm ウィンドウを閉じ、SaruTerm の MCP サーバーを停止してください。"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\SaruTerm.exe"
!define MUI_FINISHPAGE_RUN_TEXT "SaruTerm を起動する"
!define MUI_FINISHPAGE_RUN_NOTCHECKED
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH
!insertmacro MUI_LANGUAGE "Japanese"

Var NoIntegration

!macro CheckUnused FileName
  ${If} ${FileExists} "$INSTDIR\${FileName}"
    ClearErrors
    FileOpen $0 "$INSTDIR\${FileName}" a
    ${If} ${Errors}
      MessageBox MB_OK|MB_ICONSTOP "「${FileName}」を変更できません。SaruTerm の全ウィンドウを閉じ、SaruTerm の MCP サーバーを停止してからやり直してください。" /SD IDOK
      SetErrorLevel 2
      Abort
    ${EndIf}
    FileClose $0
  ${EndIf}
!macroend

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "SaruTerm には 64 ビットの Windows が必要です。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  SetShellVarContext current
  SetRegView 64
  ; The isolated smoke test uses /NoIntegration to avoid changing the user's shell.
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/NoIntegration" $1
  ${IfNot} ${Errors}
    StrCpy $NoIntegration "1"
  ${EndIf}
FunctionEnd

Function ValidateInstallDirectory
  System::Call 'kernel32::GetFullPathNameW(w "$INSTDIR", i ${NSIS_MAX_STRLEN}, w .r0, p 0) i.r1'
  ${If} $1 == 0
  ${OrIf} $1 >= ${NSIS_MAX_STRLEN}
    Goto bad_directory
  ${EndIf}
  StrCpy $INSTDIR $0
  ${GetRoot} "$INSTDIR" $0
  ${If} $INSTDIR == $0
  ${OrIf} $INSTDIR == "$0\"
    Goto bad_directory
  ${EndIf}
  IfFileExists "$INSTDIR\*" 0 done
  ReadINIStr $0 "$INSTDIR\SaruTerm.install.ini" "Install" "Product"
  ${If} $0 != "${PRODUCT_ID}"
    System::Call 'shlwapi::PathIsDirectoryEmptyW(w "$INSTDIR") i.r0'
    ${If} $0 == 0
      Goto bad_directory
    ${EndIf}
  ${EndIf}
  !insertmacro CheckUnused "SaruTerm.exe"
  !insertmacro CheckUnused "SaruTerm.Mcp.exe"
  Goto done
bad_directory:
  MessageBox MB_OK|MB_ICONSTOP "空のフォルダー、または SaruTerm をインストール済みのフォルダーを選択してください。" /SD IDOK
  SetErrorLevel 2
  Abort
done:
FunctionEnd

Section "SaruTerm 本体（必須）" SEC_APP
  SectionIn RO
  Call ValidateInstallDirectory
  SetOutPath "$INSTDIR"
  WriteINIStr "$INSTDIR\SaruTerm.install.ini" "Install" "Product" "${PRODUCT_ID}"
  File /r "${PAYLOAD_DIR}/*"
  WriteINIStr "$INSTDIR\SaruTerm.install.ini" "Install" "Version" "${PRODUCT_VERSION}"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  ${If} $NoIntegration != "1"
    WriteRegStr HKCU "Software\SaruTerm" "InstallDir" "$INSTDIR"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "SaruTerm"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${PRODUCT_VERSION}"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "SaruTerm"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" '"$INSTDIR\SaruTerm.exe",0'
    WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegStr HKCU "${UNINSTALL_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
    WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
    ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
    WriteRegDWORD HKCU "${UNINSTALL_KEY}" "EstimatedSize" $0
    CreateDirectory "$SMPROGRAMS\SaruTerm"
    CreateShortcut "$SMPROGRAMS\SaruTerm\SaruTerm.lnk" "$INSTDIR\SaruTerm.exe" "" "$INSTDIR\SaruTerm.exe" 0
    CreateShortcut "$SMPROGRAMS\SaruTerm\アンインストール.lnk" "$INSTDIR\Uninstall.exe"
  ${EndIf}
SectionEnd

Section /o "デスクトップにショートカットを作成" SEC_DESKTOP
  ${If} $NoIntegration != "1"
    CreateShortcut "$DESKTOP\SaruTerm.lnk" "$INSTDIR\SaruTerm.exe" "" "$INSTDIR\SaruTerm.exe" 0
    WriteINIStr "$INSTDIR\SaruTerm.install.ini" "Install" "DesktopShortcut" "1"
  ${EndIf}
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_APP} "ターミナル、MCP サーバー、.NET ランタイムをインストールします。Microsoft Edge WebView2 ランタイムが別途必要です。"
  !insertmacro MUI_DESCRIPTION_TEXT ${SEC_DESKTOP} "現在のユーザーのデスクトップに SaruTerm のショートカットを作成します。"
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Function un.onInit
  SetShellVarContext current
  SetRegView 64
  ReadINIStr $0 "$INSTDIR\SaruTerm.install.ini" "Install" "Product"
  ${If} $0 != "${PRODUCT_ID}"
    MessageBox MB_OK|MB_ICONSTOP "SaruTerm のインストール先を確認できません。削除を中止します。" /SD IDOK
    SetErrorLevel 2
    Abort
  ${EndIf}
  !insertmacro CheckUnused "SaruTerm.exe"
  !insertmacro CheckUnused "SaruTerm.Mcp.exe"
FunctionEnd

Section "Uninstall"
  ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallLocation"
  ${If} $0 == $INSTDIR
    DeleteRegKey HKCU "${UNINSTALL_KEY}"
    Delete "$SMPROGRAMS\SaruTerm\SaruTerm.lnk"
    Delete "$SMPROGRAMS\SaruTerm\アンインストール.lnk"
    RMDir "$SMPROGRAMS\SaruTerm"
    ReadINIStr $1 "$INSTDIR\SaruTerm.install.ini" "Install" "DesktopShortcut"
    ${If} $1 == "1"
      Delete "$DESKTOP\SaruTerm.lnk"
    ${EndIf}
  ${EndIf}
  ReadRegStr $0 HKCU "Software\SaruTerm" "InstallDir"
  ${If} $0 == $INSTDIR
    DeleteRegValue HKCU "Software\SaruTerm" "InstallDir"
    DeleteRegKey /ifempty HKCU "Software\SaruTerm"
  ${EndIf}
  !include "${UNINSTALL_MANIFEST}"
  Delete "$INSTDIR\SaruTerm.install.ini"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
