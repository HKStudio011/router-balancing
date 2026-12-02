@echo off
pwsh -NoProfile -File "%~dp0LegacyRecovery.ps1" -InstallRoot "%~dp0" %*
