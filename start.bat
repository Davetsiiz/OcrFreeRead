@echo off
title OCR Free Read - Baslatiliyor...
echo ==========================================
echo   OCR Free Read (.NET + Vue + PaddleOCR)
echo ==========================================
echo.
echo Tarayicida http://localhost:5000 acilacak...
echo (Ilk acilista OCR modeli otomatik indirilebilir, lutfen bekleyin)
echo.
start "" "http://localhost:5000"
dotnet run --urls "http://localhost:5000"
pause
