<div align="center">

![TwinSeat/02 Banner](docs/assets/banner.svg)

# TwinSeat/02

**Вторая независимая оболочка Windows 11 Pro для удалённых игр и работы через Moonlight — без перехвата управления ПК.**

[![Release](https://img.shields.io/github/v/release/Nuttme11/TwinSeat?style=flat-square&color=b5ff7c&labelColor=111313)](https://github.com/Nuttme11/TwinSeat/releases/latest)
[![Platform](https://img.shields.io/badge/Windows-11%20Pro%2B-67d8ff?style=flat-square&labelColor=111313)](#требования)
[![Stack](https://img.shields.io/badge/.NET-10.0-b5ff7c?style=flat-square&labelColor=111313)](#сборка-из-исходников)
[![Streaming](https://img.shields.io/badge/Moonlight-Sunshine%20%2F%20Apollo-f1f6f1?style=flat-square&labelColor=111313)](#архитектура)
[![Network](https://img.shields.io/badge/VPN-Tailscale-67d8ff?style=flat-square&labelColor=111313)](#сеть-и-безопасность)
[![License](https://img.shields.io/badge/License-MIT-b5ff7c?style=flat-square&labelColor=111313)](LICENSE)

[Возможности](#-возможности) • [Архитектура](#-архитектура) • [Быстрый старт](#-быстрый-старт) • [Обновления](#-автообновление-через-github-releases) • [Сборка](#-сборка-из-исходников)

</div>

---

## Зачем нужен TwinSeat

Обычно подключение через **Moonlight / Sunshine / Apollo** забирает основной экран, мышь и клавиатуру ПК. **TwinSeat/02** поднимает вторую независимую сессию на базе нативных Windows **Child Sessions** (`WTSEnableChildSessions`) и отдельного портативного инстанса **Sunshine** на свободном блоке портов (`48984–49010`), чтобы:

- **Человек за ПК** спокойно работал и играл на основном мониторе (со своим Apollo `:47989`, мышью, клавиатурой и звуком).
- **Ты с ноутбука** подключался через **Moonlight по Tailscale** в 1 клик к своему отдельному рабочему столу — со **своей мышью, клавиатурой, геймпадом и звуком**.
- **Все файлы были общими** (один диск без копирования и поисков), а **браузеры, Steam и программы открывались изолированно** через профили (`IAppIsolationProvider`).

---

## Возможности

| Фича | Описание |
| :--- | :--- |
| **Zero-hijack Multi-Seat** | Нативная **Windows Child Session** — без виртуальных машин (Hyper-V) и без патча `termsrv.dll` |
| **Совместимость с Apollo** | Автоматически обходит диапазон портов основного Apollo (`47984–48010`) и занимает `48984–49010` |
| **Общие файлы + изоляция приложений** | `Desktop`, `Documents`, `Downloads`, `SteamLibrary` общие; Chrome / Firefox / Steam / Discord получают раздельные профили (`Desktop\Seat2-Apps`) |
| **Задел под Sandboxie-Plus** | Архитектура `IAppIsolationProvider` готова к подключению песочницы вторым этапом |
| **Мониторинг RTX 3070 / NVIDIA** | Живая телеметрия **VRAM / GPU / NVENC** через `nvidia-smi` с предупреждением при `≥ 85%` VRAM |
| **Безопасный твик 60 FPS** | Настраивает `DWMFRAMEINTERVAL` с автоматическим бэкапом и откатом в 1 клик |
| **Pixel Brutalist UI + кастомизация** | Встроенный WebView2-интерфейс с живым пиксельным глобусом, **RU/EN**, выбором акцента, затемнением фона, **Glass-эффектом (Blur / Opacity)**, `CRT Scanlines` и паузой рендера в трее (`0% GPU`) |
| **GitHub Auto-Update** | Проверка новых релизов, обязательная сверка **`SHA-256`**, бэкап `.bak` и безопасное самообновление |

---

## Архитектура

```mermaid
flowchart LR
    Laptop["Ноутбук (Win 10)\nMoonlight"] -->|"Tailscale :48989"| ChildSun["Sunshine (Seat 2)\n48984–49010"]
    subgraph HostPC["Хост-ПК (Windows 11 Pro + RTX 3070)"]
        subgraph S1["Seat 1 • Основной ПК"]
            MainUser["Пользователь за ПК\n+ Apollo :47989"]
            HostAgent["TwinSeat.exe --host\n(Tray + WebView2 UI)"]
        end
        subgraph S2["Seat 2 • Child Session"]
            SeatAgent["TwinSeat.exe --seat"]
            ChildSun
            Apps["Профили браузеров / Steam\n(общие файлы диска)"]
        end
        HostAgent -->|"WTSEnableChildSessions\n+ loopback RDP (60 FPS)"| S2
        HostAgent <-->|"Named Pipe (ACL: User SID)"| SeatAgent
    end
```

### Структура решения (`TwinSeat.slnx`)

```text
TwinSeat/
├── .github/workflows/release.yml   # Автосборка и публикация GitHub Release по тегу v*
├── docs/
│   ├── DESIGN.md                   # Полная спека, ограничения и Decision Log (D1–D10)
│   └── assets/banner.svg           # Баннер для README
├── src/
│   ├── TwinSeat.Core/              # Конфиг, порты, backoff, DWM расчёт, GitHub-апдейтер
│   ├── TwinSeat.Streaming/         # Генератор конфига и менеджер портативного Sunshine
│   ├── TwinSeat.Profiles/          # CliProfileIsolationProvider и генератор ярлыков
│   ├── TwinSeat.Win32/             # Child Sessions, DWM бэкап, Named Pipe, Tailscale, nvidia-smi
│   └── TwinSeat.App/               # WinForms Tray + WebView2 мост + встроенный UI
└── tests/TwinSeat.Tests/           # xUnit-тесты ядра, портов, конфигов и апдейтера
```

---

## Требования

- **Хост-ПК:** Windows 11 Pro / Enterprise / Education (`Build 22000+`, для Child Sessions)
- **GPU:** желательно NVIDIA (например, RTX 3070) с поддержкой **NVENC**
- **WebView2 Runtime:** Microsoft Edge WebView2 (в Windows 11 обычно уже установлен)
- **Стрим-сервер для Seat 2:** портативный **`sunshine.exe`** (отдельно от основного Apollo)
- **Сеть:** **Tailscale** (или LAN)
- **Клиент:** **Moonlight** на ноутбуке / планшете / телефоне

---

## Быстрый старт

1. Скачай красивый установщик **`TwinSeat-Setup.exe`** *(или портативный **`TwinSeat.exe`**)* из раздела [**Releases**](https://github.com/Nuttme11/TwinSeat/releases/latest) (`.NET` ставить не нужно — сборка `self-contained`).
2. В установщике отметь нужные опции (он сам скачает портативный **`sunshine.exe`**, создаст ярлыки, настроит автозапуск, Firewall LAN+Tailscale и твик `DWMFRAMEINTERVAL` 60 FPS с бэкапом).
3. Нажми **`{ ЗАПУСТИТЬ TWINSEAT }`** — при первом запуске открой вкладку **`[04] МАСТЕР`** и проверь галочки, затем нажми **`{ ЗАПУСТИТЬ SEAT_02 }`**.
4. На ноутбуке в **Moonlight** один раз добавь адрес **`<Tailscale-IP>:48989`** (копируется кнопкой **`{ COPY MOONLIGHT }`**). Для первичного PIN-кода нажми **`PIN UI`** (`https://localhost:48990`).

---

## Сеть и безопасность

- **Никаких пробросов портов в публичный интернет** — доступ только через **Tailscale / LAN**.
- `upnp = disabled`, `origin_web_ui_allowed = lan` в сгенерированном `sunshine.conf`.
- **Карта портов** (без конфликта с Apollo):
  - `Apollo (Seat 1)`: `47984–48010`
  - `TwinSeat Sunshine (Seat 2)`: `48984–49010` (при занятости автоматически сдвигается на `+100`)
- **Named Pipe (`\\.\pipe\TwinSeatControl`)** защищён ACL только для SID текущего пользователя.
- Пароли и токены **не хранятся** в `config.json`.

---

## Честные ограничения

- **Steam:** два одновременно запущенных онлайн-инстанса на одном аккаунте не работают (ограничение Valve). Рабочие варианты: *1 онлайн + 1 оффлайн*, либо *2 аккаунта через Family Sharing* с общей папкой `SteamLibrary`.
- **Античиты:** отсутствие VM сильно помогает, но самые жёсткие kernel-античиты (например, Vanguard / FACEIT) нужно проверять точечно внутри Child Session (вне песочниц).
- **VRAM (8 ГБ на RTX 3070):** две тяжёлые современные игры одновременно могут упираться в видеопамять — следи за шкалой VRAM в **`[01] ОБЗОР`**.

---

## Автообновление через GitHub Releases

Репозиторий по умолчанию уже настроен на **`Nuttme11/TwinSeat`**.

Чтобы выпустить новую версию для всех своих устройств:

```powershell
git tag v0.2.0
git push origin main --tags
```

GitHub Actions (`.github/workflows/release.yml`) автоматически:
1. Прогонит `dotnet test`.
2. Соберёт single-file `win-x64` **`TwinSeat.exe`**.
3. Посчитает **`SHA256SUMS.txt`**.
4. Создаст **GitHub Release** — и запущенные `TwinSeat.exe` сами покажут кнопку **`{ UPDATE v0.2.0 }`**.

---

## Сборка из исходников

```powershell
dotnet test TwinSeat.slnx -c Release
dotnet publish src/TwinSeat.App/TwinSeat.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -o publish/win-x64
```

Подробная документация и журнал архитектурных решений: [docs/DESIGN.md](docs/DESIGN.md).

---

<div align="center">
  <sub>Сделано для одновременной работы и игр без компромиссов • Лицензия <a href="LICENSE">MIT</a></sub>
</div>
