@echo off
chcp 65001 >nul
cd /d "%~dp0"
title WoW Bot - Horde PvP

echo ============================================================
echo   WoW Auto Character Bot  (Horde / PvP)
echo ============================================================
echo.

REM ---- 1. Check Python ----
python --version >nul 2>&1
if errorlevel 1 (
  echo [ERROR] Python not found!
  echo Please install Python 3.8+ from https://www.python.org/downloads/
  echo IMPORTANT: check "Add Python to PATH" during install.
  echo.
  pause
  exit /b 1
)

REM ---- 2. Check / install dependencies ----
python -c "import cv2, numpy, pyautogui, pyperclip, PIL" >nul 2>&1
if errorlevel 1 (
  echo [INFO] Installing dependencies, first run may take a few minutes...
  python -m pip install pillow numpy opencv-python-headless pyautogui pyperclip -i https://mirrors.aliyun.com/pypi/simple/
  if errorlevel 1 (
    echo [INFO] Mirror failed, retrying with default source...
    python -m pip install pillow numpy opencv-python-headless pyautogui pyperclip
  )
  echo.
)

REM ---- 3. Run ----
echo [INFO] Keep the game window visible; its current size will be preserved.
echo [INFO] Do NOT move mouse / keyboard while running.
echo [INFO] Press Ctrl+C to stop.
echo.
python -u wow_bot.py %*

echo.
echo Bot stopped.
pause
