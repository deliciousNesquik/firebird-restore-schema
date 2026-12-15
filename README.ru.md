# firebird-restore-schema

**Русский** | [English](README.md)

[![Latest release](https://img.shields.io/github/v/release/deliciousNesquik/firebird-restore-schema?sort=semver)](https://github.com/deliciousNesquik/firebird-restore-schema/releases)
[![CI](https://github.com/deliciousNesquik/firebird-restore-schema/actions/workflows/ci.yml/badge.svg)](https://github.com/deliciousNesquik/firebird-restore-schema/actions/workflows/ci.yml)
[![Downloads](https://img.shields.io/github/downloads/deliciousNesquik/firebird-restore-schema/total)](https://github.com/deliciousNesquik/firebird-restore-schema/releases)
[![Platforms](https://img.shields.io/badge/platforms-Linux%20%7C%20macOS%20%7C%20Windows-blue)](#установка)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE.md)

Восстановить схему Firebird из дампа fb-dump — в порядке, который принимает база, с доказательством.

**Нативный консольный инструмент на C# — `fb-restore` — который применяет схему Firebird из дампа
[`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema) — дерево
`.sql`-файлов, один упорядоченный скрипт или пайп — в пустую базу Firebird 3/4/5 за 21 фазу
зависимостей, и доказывает восстановление побайтовым roundtrip'ом.**

fb-restore нативный и самодостаточный: .NET 10, собранный с NativeAOT — один нативный исполняемый
файл на ОС (`linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`), без .NET-рантайма и
без клиентской библиотеки Firebird на машине; проводной протокол — managed
([`FirebirdSql.Data.FirebirdClient`](https://www.nuget.org/packages/FirebirdSql.Data.FirebirdClient)).
Целевая база должна существовать и быть пустой; fb-restore никогда не создаёт и не удаляет базы и
ничего не удаляет.

Это C#-наследник Python `fb-restore` 1.0.2 — тот же интерфейс командной строки и коды выхода;
Python-линия 1.x сохранена в ветке `python` и тегах `v1.0.x` и уходит в отставку, когда этот
инструмент себя докажет (та же преемственность, которую
[`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema) совершил со
своей Python-линией).

## Оглавление

- [Безопасность](#безопасность)
- [Предыстория](#предыстория)
- [Установка](#установка)
  - [Готовые бинарники](#готовые-бинарники)
  - [Сборка из исходников](#сборка-из-исходников)
- [Использование](#использование)
  - [Командная строка](#командная-строка)
  - [Применение дампа](#применение-дампа)
  - [Доказательство: --verify](#доказательство---verify)
- [Разработка](#разработка)
- [Сопровождающие](#сопровождающие)
- [Благодарности](#благодарности)
- [Вклад](#вклад)
- [Лицензия](#лицензия)

## Безопасность

fb-restore безопасен по построению:

- Каждая транзакция — **read committed + record version + WRITE + NO WAIT**; одна транзакция на
  фазу, коммит фазой как целым: сбой оставляет все предыдущие фазы закоммиченными, и сводка об
  этом говорит.
- Инструмент **никогда не создаёт и не удаляет базу** и ничего не удаляет (`DROP` отказывает до
  любого разбора). Цель должна существовать; заселённая цель отказывает без `--force`.
- План **детерминирован**: один и тот же дамп даёт одни и те же statement'ы каждый раз.
- Пароль приходит из `ISC_PASSWORD`; он никогда не является параметром командной строки, чтобы
  не утечь в историю шелла и списки процессов. Остальные настройки соединения тоже читаются из
  переменных окружения (`FB_DATABASE`, `ISC_USER`, `FB_ROLE`, `FB_CHARSET`); см.
  [Использование](#использование).

Каждый релиз несёт `SHA256SUMS.txt` по пяти zip'ам — проверяйте перед распаковкой. Бинарники не
подписаны Developer ID и не нотаризованы (ad-hoc локальная подпись); см. [Установка](#установка).

## Предыстория

fb-restore применяет то, что пишет
[`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema): дерево — по
одному `.sql` на объект плюс манифест `.fb-dump.toml`, или один упорядоченный скрипт применения в
stdout. Контракт дампа описан в его
[руководстве по применению](https://github.com/deliciousNesquik/firebird-dump-schema/blob/main/docs/applying-the-script.md);
этот инструмент реализует этот контракт и доказывает его.

Он начинался как Python 1.x инструмент ([`fb-restore`](https://github.com/deliciousNesquik/fb-restore),
1.0.2) и переписан на C# по тем же причинам, что и его брат dump: тот же интерфейс, канонический
вывод, NativeAOT-бинарники, managed-протокол. Python-линия 1.x сохранена в ветке `python` и тегах
`v1.0.x`; она уходит в отставку, когда этот инструмент себя докажет (та же преемственность, что
совершил dump — его
[ADR-0002](https://github.com/deliciousNesquik/firebird-dump-schema/blob/main/docs/adr/0002-no-parity-canonical-csharp.md) —
форма этого репозитория).

Проектные решения и их причины лежат в [ADR](docs/adr/); план разработки и его ворота — в
[PLAN.md](PLAN.md); термины из документации, кода и ADR — по
[GLOSSARY](https://github.com/deliciousNesquik/firebird-dump-schema/blob/main/GLOSSARY.md) dump'а.

## Установка

### Готовые бинарники

Zip'ы по платформам на странице
[**Releases**](https://github.com/deliciousNesquik/firebird-restore-schema/releases) — скачайте,
распакуйте, запускайте. Клиентская библиотека Firebird не нужна.

| Файл | Платформа |
| :--- | :--- |
| `fb-restore-<version>-linux-x64.zip` | Linux x64 |
| `fb-restore-<version>-linux-arm64.zip` | Linux ARM64 |
| `fb-restore-<version>-osx-arm64.zip` | macOS Apple Silicon |
| `fb-restore-<version>-osx-x64.zip` | macOS Intel |
| `fb-restore-<version>-win-x64.zip` | Windows x64 |

На всех платформах одинаково: распаковать, запустить.

Версия в имени файла — тег релиза без префикса `v`. Каждый релиз несёт `SHA256SUMS.txt` по пяти
zip'ам; проверяйте перед распаковкой:

```bash
sha256sum -c SHA256SUMS.txt      # Linux; на macOS: shasum -a 256 -c SHA256SUMS.txt
```

Бинарники не подписаны Developer ID и не нотаризованы — `codesign -dv` показывает ad-hoc
локальную подпись. На macOS Gatekeeper помещает скачанный zip в карантин и отказывает на первом
запуске; после распаковки снимите атрибут карантина:

```bash
xattr -d com.apple.quarantine fb-restore
```

### Сборка из исходников

Нужен [.NET 10 SDK](https://dotnet.microsoft.com/download) плюс тулчейн NativeAOT для вашей ОС —
Xcode command line tools на macOS, clang на Linux, и workload Visual Studio "Desktop development
with C++" на Windows.

```bash
git clone https://github.com/deliciousNesquik/firebird-restore-schema.git
cd firebird-restore-schema

dotnet build                                                # 0 предупреждений (TreatWarningsAsErrors)
dotnet test                                                 # весь набор, серийно
dotnet publish src/FirebirdRestoreSchema -r osx-arm64 -p:PublishAot=true   # один нативный бинарник на RID
```

## Использование

`fb-restore` применяет дамп fb-dump — каталог дерева, файл скрипта или пайп — в пустую базу
Firebird 3/4/5 и печатает отчёт по фазам в stderr; только `--plan` и сравнение `--verify` пишут в
stdout:

```bash
# порядок применения, печатается в stdout — байт-в-байт как написал бы fb-dump; без соединения
fb-restore schema/ --plan

# применить всё в пустую цель (она должна существовать; инструмент не создаёт и не удаляет базы)
fb-restore schema/ -d localhost/3050:target.fdb -u SYSDBA

# применить подмножество, целыми файлами (таблица приносит свои ключи, комментарии и гранты)
fb-restore schema/ LC_PARENT LC_CHILD -d target.fdb

# доказательство: применить в заранее существующую пустую scratch-базу, сдампить её установленным
# fb-dump и сравнить байт-в-байт с планом
fb-restore schema/ --verify localhost/3050:scratch.fdb --fb-dump /путь/к/fb-dump
```

### Командная строка

Параметры соединения: `-d/--database`, `-u/--user`, `-r/--role`, `--charset` или окружение
(`FB_DATABASE`, `ISC_USER`, `ISC_PASSWORD` — пароль никогда не является параметром командной
строки, `FB_ROLE`, `FB_CHARSET`). Режимы и предохранители: `--plan`, `--verify SCRATCH_DSN`
(с `--fb-dump ПУТЬ`), `--strict` (без отложенных ретраев), `--force` (продолжить после
возражения преполёта), `--retry-rounds N`, `--max-errors N`, `--write-failed FILE`, `--stubs
auto|always|never`, `--allow-unknown`, `--skip ФАЗА[,ФАЗА...]`, `--type ТИП` + выбор по именам
(только дерево), `--with-database`, `-q/--quiet`, `-v/--verbose`, `--version`, `--help`.

Коды выхода: `0` — применено; `1` — инфраструктура (соединение, возражение преполёта, фатальная
ошибка движка); `2` — ошибка использования или вход, от которого инструмент отказывается; `3` —
неполно: statement'ы оставлены непримененными и названы в отчёте.

### Применение дампа

Инструкции классифицируются по начальным словам и сортируются в собственные фазы fb-dump: роли
(получатели грантов) первее, таблицы без ключей — таблицы не ссылаются друг на друга, заголовки
рутин с пустыми телами раньше настоящих тел — порядок вызовов не важен, DDL- и database-триггеры
последними — они ни на чём не срабатывают. Одна транзакция на фазу, коммит фазой как целым;
отложенные ретраи с жёсткими ограничителями (`--retry-rounds`, потолок defer) разбирают
отложенные ссылки, которые документирует дамп. Упавший коммит переигрывается по одной
инструкции, чтобы ошибка досталась своей инструкции, а не той, что выполнилась последней.
`DROP`, `CREATE DATABASE` и `CONNECT` отказывают до любого разбора; инструмент ничего не удаляет.

## Разработка

```bash
dotnet build                                                   # 0 предупреждений (TreatWarningsAsErrors)
dotnet test                                                    # весь набор, серийно
dotnet test -- --filter-class FirebirdRestoreSchema.Tests.RenderTests  # один класс
dotnet publish src/FirebirdRestoreSchema -r osx-arm64 -p:PublishAot=true   # один нативный бинарник на RID
```

Контракт с `fb-dump` приколот коммитнутыми голденами: `--plan` воспроизводит скрипт `fb-dump`
2.2.0 байт-в-байт — из скрипта, из дерева и через пайп. Живые ворота
(`docs/live-gate-2026-12-14.md`) применили реальное продакшн-дерево метаданных (13,575 файлов,
WIN1251, 16K страниц) к Firebird 5.0.3: 44,906 из 44,942 statements в 21 фазе, re-dump
восстановленной базы байт-в-байт равен плану.

## Сопровождающие

[@deliciousNesquik](https://github.com/deliciousNesquik)

## Благодарности

Команда [Firebird](https://www.firebirdsql.org/); Python `fb-restore` 1.x — поведенческая спека и
оракул, против которого верифицирован этот инструмент; и брат
[`firebird-dump-schema`](https://github.com/deliciousNesquik/firebird-dump-schema) — дамп, под
восстановление которого этот инструмент строился, чью документацию и workflow'ы зеркалит этот
репозиторий.

## Вклад

PR приветствуются — домовые правила в [AGENTS.md](AGENTS.md): TDD с падающим тестом первым, ноль
предупреждений, conventional commits, и весь набор перед «готово».

## Лицензия

[MIT](LICENSE.md)
