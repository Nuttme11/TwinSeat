# Project Context — TwinSeat/02

> Главный ориентир для агента. Обновляй точечно после значимых изменений (цель ≤ 150 строк). Без секретов и паролей.

## Цель и стек
- **Суть:** Бесплатный `TwinSeat.exe` для одновременной работы и игр на Windows 11 Pro (RTX 3070): локальная сессия + Apollo (`:47989`) и удалённая Child Session + Sunshine (`:48989+`) для Moonlight через Tailscale с общими файлами, изолированными профилями приложений и автообновлением с GitHub Releases.
- **Стек / окружение:** C# / .NET 10 (`TwinSeat.slnx`), WinForms Tray + WebView2 UI, xUnit. Dev-машина: Win 10 (`.NET SDK 10.0.401`, `git 2.56.1`). Host-машина: Win 11 Pro + RTX 3070 (8 ГБ) + Tailscale + Apollo.
- **Запуск / тесты / релиз:**
  - Тесты: `dotnet test tests\TwinSeat.Tests\TwinSeat.Tests.csproj -c Release`
  - Публикация exe: `dotnet publish src\TwinSeat.App\TwinSeat.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish\win-x64`
  - Готовый бинарник: `publish\win-x64\TwinSeat.exe` + `SHA256SUMS.txt`

## Карта ключевых файлов и ссылок
- `docs/DESIGN.md` — полная архитектура, допущения, Decision Log (D1–D10), автообновление
- `README.md` — инструкция по локальной сборке и выпуску релизов на GitHub
- `.github/workflows/release.yml` — GitHub Actions CI/CD по тегу `v*`
- `src/TwinSeat.Core/` — модели, `ConfigStore`, `PortAllocator`, `RestartBackoff`, `DwmFrameIntervalCalculator`, `GitHubReleaseUpdater`
- `src/TwinSeat.Installer/` — Pixel Brutalist установщик `TwinSeat-Setup.exe` (оффлайн-копия или загрузка с GitHub Releases, автозагрузка Sunshine, ярлыки, автозапуск, Firewall, DWM бэкап, запись удаления)
- `src/TwinSeat.Streaming/` — `SunshineConfigGenerator`, `SunshineHostManager`, `SunshineDownloader` (`LizardByte/Sunshine`)
- `src/TwinSeat.Profiles/` — `CliProfileIsolationProvider` (`IAppIsolationProvider`), `ShortcutGenerator`
- `src/TwinSeat.Win32/` — `WindowsChildSessionManager` (`MsTscAx` `ConnectToChildSession` + `CreateProcessAsUserW`), `WindowsSystemTools` (Firewall/schtasks/Admin/Apollo), `RegistryTweakService`, `NamedPipeControlServer`, `WindowsNetworkInspector`, `NvidiaTelemetryProvider`, `AutostartHelper`
- `src/TwinSeat.App/` — `Program.cs` (`--host`/`--seat`), `MainForm.cs` (live Tray + WebView2 мост), `wwwroot/index.html` (100% реальные данные + `[06] ЛОГИ` + автозагрузка Sunshine)
- `tests/TwinSeat.Tests/CoreAndServicesTests.cs` — 7/7 xUnit-тестов

## Текущие задачи
- [x] Спроектировать архитектуру и утвердить Pixel Brutalist UI-макет
- [x] Реализовать `TwinSeat.slnx` (Core, Streaming, Profiles, Win32, App, Tests)
- [x] Добавить GitHub Releases автообновление (`SHA-256` проверка + self-swap + `.github/workflows/release.yml`)
- [x] Прогнать `dotnet test` (7/7 пройдено) и собрать single-file `TwinSeat.exe` (~49.7 МБ)
- [x] Подключить GitHub-репозиторий (`https://github.com/Nuttme11/TwinSeat`), запушить `main` и тег `v0.1.0`
- [x] Выпустить релиз `v0.4.0` (run `53141437655`): интерактивные модалки «Выбрать порт» и «Очистить порты» (`WindowsPortManager` с защитой системных процессов и основного Apollo), фиксация порта (`LockPort`), авто-открытие `PIN UI` (`AutoOpenPinUi`), светофор здоровья в шапке (`SEAT 2 · ПОРТ · PIN UI`), кнопка «СБРОСИТЬ ПРИВЯЗКУ» (`401`/`409`), индикатор звука (`REMOTE AUDIO // ISOLATED`), «СКОПИРОВАТЬ ДИАГНОСТИКУ», 8/8 тестов
- [ ] Прогнать smoke-чеклист на хост-ПК (Win 11 Pro + RTX 3070 + портативный Sunshine + Moonlight/Tailscale + тест античитов)

## Ключевые решения и правила
- D1–D2: Bare-metal Win 11 Pro без VM и без патча `termsrv.dll`.
- D4–D6: Tailscale/LAN only, порты `48984–49010` (без конфликта с Apollo `:47989`).
- D5: `IAppIsolationProvider` (MVP: CLI-профили; задел под `Sandboxie-Plus`).
- D8–D9: Pixel Brutalist UI встроен как `EmbeddedResource` в WebView2; анимация фона на паузе в трее.
- D10: Автообновление через GitHub Releases с обязательной сверкой `SHA256SUMS.txt`.

## Известные ловушки и блокеры
- Два онлайн-Steam на одном аккаунте не работают (нужен оффлайн-режим или второй аккаунт с Family Sharing).
- Портативный `sunshine.exe` нужно положить в `%LOCALAPPDATA%\TwinSeat\sunshine\` на хост-ПК (или указать путь в `config.json`).
- Для записи/отката `DWMFRAMEINTERVAL` и первого `WTSEnableChildSessions` нужны права администратора.
- На сборке есть 1 некритичное предупреждение `MSB3277` от пакета `Microsoft.Web.WebView2` (`WindowsBase` 4.0 vs 5.0).

## Последний статус и следующий шаг
- **Обновлено:** 2027-01-01
- **Сделано:** Опубликован релиз `v0.4.0` (выбор и безопасная очистка портов, фиксация порта, авто-открытие `PIN UI`, светофор в шапке, сброс привязки `401`/`409`, индикатор звука и копирование диагностики), 8/8 тестов пройдены.
- **Следующий шаг:** Проверить `v0.4.0` на хост-ПК (выбор/очистка портов, авто-открытие `PIN UI`, раздельный звук и сброс привязки).
