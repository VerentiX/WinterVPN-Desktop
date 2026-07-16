<p align="center">
  <img src="assets/zimavpn.png" width="150" alt="ЗимаVPN">
</p>

<h1 align="center">ЗимаVPN Desktop</h1>

<p align="center">
  Windows-клиент Xray с умным выбором маршрутов P0/P5/P10.
</p>

<p align="center">
  <a href="https://github.com/VerentiX/WinterVPN-Desktop/releases"><img src="https://img.shields.io/github/v/release/VerentiX/WinterVPN-Desktop?label=release" alt="Release"></a>
  <img src="https://img.shields.io/badge/.NET-10.0-512BD4" alt=".NET 10">
  <img src="https://img.shields.io/badge/platform-Windows-0078D6" alt="Windows">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPLv3-blue" alt="GPLv3"></a>
</p>

> Проект находится на раннем этапе переноса Android-версии WinterVPN. Основа интерфейса и запуска ядра взята из v2rayN, а логика приоритетного failover перенесена из ЗимаVPN для Android.

## Возможности

- Xray Core, системный прокси и TUN-режим;
- импорт обычных подключений, подписок и пользовательских JSON-конфигураций;
- приоритеты маршрутов `P0`, `P5`, `P10` и далее;
- выбор минимального пинга среди маршрутов одного приоритета;
- проверка только активного маршрута в обычном режиме;
- параллельная проверка запасных маршрутов после отказа;
- сохранение выбранного маршрута при перезапуске ядра;
- автоматический возврат на восстановившийся маршрут более высокого приоритета;
- отдельные настраиваемые интервалы проверки, таймаута и возврата;
- endpoint проверки берётся из `burstObservatory.pingConfig.destination` пользовательского JSON.

## Логика выбора

```text
P0 доступен? ── да ──> выбрать минимальный пинг внутри P0
      │
      нет
      ▼
P5 доступен? ── да ──> выбрать минимальный пинг внутри P5
      │
      нет
      ▼
P10 и следующие приоритеты
```

После выбора проверяется только активный маршрут. При его отказе остальные кандидаты проверяются параллельно, поэтому клиент не ждёт отдельный полный таймаут для каждого маршрута.

Значения по умолчанию:

- проверка активного маршрута — 5 секунд;
- таймаут одной проверки — 4 секунды;
- первая проверка восстановления более высокого приоритета — 5 минут;
- максимальный интервал восстановления — 10 минут.

Эти значения доступны в настройках интерфейса и сохраняются в конфигурации приложения.

## Совместимый JSON

Умная логика включается только для Xray-конфигураций, содержащих:

- `burstObservatory`;
- правило для inbound `auto-proxy-in`;
- цепочку balancer’ов;
- outbound-теги формата `route-p0000-*`, `route-p0005-*` и так далее.

Пример endpoint проверки:

```json
{
  "burstObservatory": {
    "subjectSelector": ["route-"],
    "pingConfig": {
      "destination": "https://www.gstatic.com/generate_204",
      "interval": "20s"
    }
  }
}
```

Исходный пользовательский JSON не перезаписывается. На время запуска ЗимаVPN создаёт runtime-конфигурацию с отдельным локальным HTTP-входом для каждого маршрута.

## Сборка

Требования:

- Windows 10/11;
- .NET 10 SDK;
- Visual Studio 2022/2026 с поддержкой .NET Desktop либо командная строка.

```powershell
cd v2rayN
dotnet restore v2rayN.slnx
dotnet build v2rayN.slnx -c Release
```

Основные проекты:

- `ServiceLib` — конфигурация, запуск ядер и smart priority failover;
- `v2rayN` — Windows WPF-интерфейс;
- `v2rayN.Desktop` — Avalonia-интерфейс;
- `ServiceLib.Tests` — unit-тесты логики конфигурации.

## Обновление Xray Core

Версия Xray поставляется отдельно от интерфейса и управляется менеджером ядер. Обновление приложения и обновление Xray — независимые операции. Перед выпуском новой версии необходимо проверить пользовательский JSON, TUN, системный прокси и переход между приоритетами.

## Происхождение и лицензия

ЗимаVPN Desktop основан на [2dust/v2rayN](https://github.com/2dust/v2rayN) и использует [XTLS/Xray-core](https://github.com/XTLS/Xray-core). Исходные лицензии и уведомления зависимостей сохранены.

Проект распространяется по лицензии [GNU GPLv3](LICENSE).
