# TwinSeat/02

Бесплатная Windows-утилита на **C# / .NET 10** (трей + WebView2 UI в стиле Pixel Brutalist) для одновременной работы и игр на **Windows 11 Pro + RTX 3070**:

- **Seat 1 (основной ПК):** физический монитор, мышь, клавиатура, звук и существующий **Apollo** (`:47989`).
- **Seat 2 (удалённый Moonlight через Tailscale):** нативная Windows **Child Session** + портативный **Sunshine** (`:48989+`), свой ввод, свой звук (`Remote Audio`), общие файлы на одном диске и изолированные профили приложений (`IAppIsolationProvider`).
- **Без VM** (bare-metal ради античитов) и **без патча `termsrv.dll`**.
- **Автообновление через GitHub Releases** с проверкой `SHA-256`.

## Выпуск новой версии на GitHub (автосборка)

1. В `[05] НАСТРОЙКИ → ОБНОВЛЕНИЯ` (или в `%LOCALAPPDATA%\TwinSeat\config.json`) укажи свой репозиторий в формате `owner/repo` (например, `vladk/TwinSeat`).
2. Чтобы выпустить релиз:
   ```powershell
   git tag v0.2.0
   git push origin main --tags
   ```
3. GitHub Actions (`.github/workflows/release.yml`) сам прогонит `dotnet test`, соберёт single-file `TwinSeat.exe`, посчитает `SHA256SUMS.txt` и создаст GitHub Release.
4. Все запущенные экземпляры `TwinSeat.exe` увидят новую версию, скачают её, проверят `SHA-256`, сделают бэкап старого `.exe` и мягко обновятся.

## Сборка локально

```powershell
dotnet test TwinSeat.sln
dotnet publish src/TwinSeat.App/TwinSeat.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/win-x64
```

Подробная архитектура и Decision Log: [docs/DESIGN.md](docs/DESIGN.md).
