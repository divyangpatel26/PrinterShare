Unicode true
RequestExecutionLevel user
ManifestDPIAware true
ShowInstDetails nevershow
!include "MUI2.nsh"
!include "x64.nsh"

Name "PrinterShare Agent"
OutFile "../artifacts/win-x64/PrinterShareAgent-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\PrinterShare Agent"
SetCompressor zlib
!define APPKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\PrinterShareAgent"
!define RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"

!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\PrinterShareAgent.exe"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "This setup requires 64-bit Windows."
    Abort
  ${EndIf}
  checkAgent:
    System::Call 'kernel32::OpenMutexW(i 0x100000, i 0, w "Local\PrinterShareAgent.SingleInstance") p.r0'
    ${If} $0 != 0
      System::Call 'kernel32::CloseHandle(p r0)'
      MessageBox MB_RETRYCANCEL|MB_ICONINFORMATION "Quit PrinterShare Agent from its tray menu, then choose Retry to install the update." IDRETRY checkAgent
      Abort
    ${EndIf}
FunctionEnd

Section "PrinterShare Agent"
  SetOutPath "$INSTDIR"
  File "../artifacts/win-x64/PrinterShareAgent.exe"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateShortcut "$SMPROGRAMS\PrinterShare Agent.lnk" "$INSTDIR\PrinterShareAgent.exe"
  WriteRegStr HKCU "${APPKEY}" "DisplayName" "PrinterShare Agent"
  WriteRegStr HKCU "${APPKEY}" "DisplayIcon" "$INSTDIR\PrinterShareAgent.exe"
  WriteRegStr HKCU "${APPKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${APPKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${APPKEY}" "NoRepair" 1
  ReadRegStr $0 HKCU "${RUNKEY}" "PrinterShareAgent"
  ${If} $0 != ""
    WriteRegStr HKCU "${RUNKEY}" "PrinterShareAgent" '"$INSTDIR\PrinterShareAgent.exe" --minimized'
  ${EndIf}
SectionEnd

Section "Uninstall"
  ClearErrors
  Delete "$INSTDIR\PrinterShareAgent.exe"
  IfErrors 0 +3
    MessageBox MB_OK|MB_ICONSTOP "Quit PrinterShare Agent from its tray menu and run the uninstaller again."
    Abort
  ReadRegStr $0 HKCU "${RUNKEY}" "PrinterShareAgent"
  ${If} $0 == '"$INSTDIR\PrinterShareAgent.exe" --minimized'
    DeleteRegValue HKCU "${RUNKEY}" "PrinterShareAgent"
  ${EndIf}
  Delete "$SMPROGRAMS\PrinterShare Agent.lnk"
  DeleteRegKey HKCU "${APPKEY}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
