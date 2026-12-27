; The Windows installer. tools\build\package.ps1 runs makensis with these:
;   STAGE    the folder with everything that the zip archive has
;   OUTFILE  the installer to make
;   VERSION  such as 1.2.3 or 1.2.3-rc.1, and NUMBER, the same as four numbers
;   ARCH     x64 or x86
;
; install.ps1 and uninstall.ps1 do the work. This adds windows to click on and the entry in the list
; of programs. The folder cannot be chosen: a service must not run from one that others can change.
;
; Without windows:  setup.exe /S [/START=0] [/FIREWALL=1] [/HTTP3=1]     (run it as administrator)
;                   uninstall.exe /S [/REMOVEDATA=1]
; The exit code is 0 if it worked.

Unicode true
!include MUI2.nsh
!include LogicLib.nsh
!include x64.nsh
!include WinVer.nsh
!include FileFunc.nsh
!include Sections.nsh

!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\NETWebServer"

Name "NETWebServer ${VERSION}"
OutFile "${OUTFILE}"
RequestExecutionLevel admin
SetCompressor /SOLID lzma
ShowInstDetails show
ShowUninstDetails show
VIProductVersion "${NUMBER}"
VIAddVersionKey ProductName "NETWebServer"
VIAddVersionKey ProductVersion "${VERSION}"
VIAddVersionKey FileVersion "${VERSION}"
VIAddVersionKey FileDescription "NETWebServer installer (${ARCH})"
VIAddVersionKey LegalCopyright "Copyright 2026 Crash0v3r1de and the NETWebServer contributors. Apache License 2.0"

!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TEXT "This installs NETWebServer as a Windows service with an account of its own.$\r$\n$\r$\nIf it is already installed, the program is updated. Your configuration, certificates, logs and web pages are not changed."
!define MUI_FINISHPAGE_NOAUTOCLOSE
!define MUI_FINISHPAGE_TITLE "NETWebServer is installed"
!define MUI_FINISHPAGE_TEXT "The configuration is in $APPDATA\NETWebServer\conf\netwebserver.conf, and the documentation in $INSTDIR\setup\docs."
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "${STAGE}\LICENSE"
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Var PowerShell
Var Arguments

; The PowerShell of the system, also when this 32-bit program runs on a 64-bit one.
!macro FIND_FOLDERS
    SetShellVarContext all
    ${If} ${RunningX64}
        StrCpy $PowerShell "$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
        StrCpy $INSTDIR "$PROGRAMFILES64\NETWebServer"
        SetRegView 64
    ${Else}
        StrCpy $PowerShell "$SYSDIR\WindowsPowerShell\v1.0\powershell.exe"
        StrCpy $INSTDIR "$PROGRAMFILES32\NETWebServer"
    ${EndIf}
!macroend

!macro FAIL TEXT CODE
    DetailPrint "${TEXT}"
    MessageBox MB_ICONSTOP "${TEXT}" /SD IDOK
    SetErrorLevel ${CODE}
    Abort
!macroend

Section "NETWebServer" Main
    SectionIn RO
    ; Nothing of an earlier version may stay.
    RMDir /r "$INSTDIR\setup"
    SetOutPath "$INSTDIR\setup"
    File /r "${STAGE}\*.*"
    SetOutPath "$INSTDIR"
    WriteUninstaller "$INSTDIR\uninstall.exe"
    WriteRegStr HKLM "${KEY}" DisplayName "NETWebServer"
    WriteRegStr HKLM "${KEY}" DisplayVersion "${VERSION}"
    WriteRegStr HKLM "${KEY}" DisplayIcon "$INSTDIR\netwebserver.exe"
    WriteRegStr HKLM "${KEY}" Publisher "The NETWebServer project"
    WriteRegStr HKLM "${KEY}" URLInfoAbout "https://github.com/Crash0v3r1de/NETWebServer"
    WriteRegStr HKLM "${KEY}" UninstallString '"$INSTDIR\uninstall.exe"'
    WriteRegStr HKLM "${KEY}" QuietUninstallString '"$INSTDIR\uninstall.exe" /S'
    WriteRegDWORD HKLM "${KEY}" NoModify 1
    WriteRegDWORD HKLM "${KEY}" NoRepair 1
    ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
    WriteRegDWORD HKLM "${KEY}" EstimatedSize $0
SectionEnd

Section "Start the service" Start
SectionEnd
Section /o "Open TCP ports 80 and 443 in the firewall" Firewall
SectionEnd
Section /o "Open UDP port 443 for HTTP/3 in the firewall" Http3
SectionEnd

; The choices above have no work of their own. The script gets them all at once.
Section "-Install"
    StrCpy $Arguments ""
    ${If} ${SectionIsSelected} ${Start}
        StrCpy $Arguments "$Arguments -Start"
    ${EndIf}
    ${If} ${SectionIsSelected} ${Firewall}
        StrCpy $Arguments "$Arguments -FirewallPorts 80,443"
    ${EndIf}
    ${If} ${SectionIsSelected} ${Http3}
        StrCpy $Arguments "$Arguments -FirewallUdpPorts 443"
    ${EndIf}
    nsExec::ExecToLog '"$PowerShell" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$INSTDIR\setup\install.ps1"$Arguments'
    Pop $0
    ${If} $0 != 0
        !insertmacro FAIL "The installation was not completed. The lines above say why. When the cause is gone, run this installer again." 1
    ${EndIf}
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
    !insertmacro MUI_DESCRIPTION_TEXT ${Main} "The program, the service, scripts and documentation."
    !insertmacro MUI_DESCRIPTION_TEXT ${Start} "Now, and whenever Windows starts. A new installation uses port 80, which must be free."
    !insertmacro MUI_DESCRIPTION_TEXT ${Firewall} "Other computers can then reach the server."
    !insertmacro MUI_DESCRIPTION_TEXT ${Http3} "Only needed with 'listen 443 quic'."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

!macro OPTION NAME SECTION
    ${GetOptions} $Arguments "/${NAME}=" $0
    ${IfNot} ${Errors}
        ${If} $0 == 1
            !insertmacro SelectSection ${SECTION}
        ${Else}
            !insertmacro UnselectSection ${SECTION}
        ${EndIf}
    ${EndIf}
!macroend

Function .onInit
    !insertmacro FIND_FOLDERS
    !if ${ARCH} == x64
        ${IfNot} ${RunningX64}
            !insertmacro FAIL "This is the installer for 64-bit Windows. Use the one for x86." 1
        ${EndIf}
    !endif
    ${IfNot} ${AtLeastWin10}
    ${OrIfNot} ${AtLeastBuild} 17763
        !insertmacro FAIL "Windows 10 version 1809 or Windows Server 2019 is needed." 1
    ${EndIf}
    ${GetParameters} $Arguments
    !insertmacro OPTION START ${Start}
    !insertmacro OPTION FIREWALL ${Firewall}
    !insertmacro OPTION HTTP3 ${Http3}
FunctionEnd

Function un.onInit
    !insertmacro FIND_FOLDERS
FunctionEnd

Section "Uninstall"
    StrCpy $1 ""
    ${GetParameters} $Arguments
    ${GetOptions} $Arguments "/REMOVEDATA=" $0
    ${If} $0 == 1
        StrCpy $1 " -RemoveData"
    ${Else}
        MessageBox MB_YESNO|MB_ICONQUESTION|MB_DEFBUTTON2 "Also delete the configuration, certificates, logs and web pages in $APPDATA\NETWebServer?" /SD IDNO IDNO keep
        StrCpy $1 " -RemoveData"
        keep:
    ${EndIf}
    ; "-Command", because "-File" cannot pass -Confirm:$false.
    nsExec::ExecToLog `"$PowerShell" -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "try { & '$INSTDIR\setup\uninstall.ps1' -Confirm:$$false$1 } catch { Write-Host $$_; exit 1 }"`
    Pop $0
    ${If} $0 != 0
        !insertmacro FAIL "NETWebServer was not removed. The lines above say why." 1
    ${EndIf}
    RMDir /r "$INSTDIR\setup"
    Delete "$INSTDIR\uninstall.exe"
    RMDir "$INSTDIR"
    DeleteRegKey HKLM "${KEY}"
SectionEnd
