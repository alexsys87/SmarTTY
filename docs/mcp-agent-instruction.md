[← К оглавлению документации](../README.md#документация) · [AI-агенты и MCP](mcp.md)

# Инструкция для другого AI-агента: подключение к терминалу SmarTTY

Эта памятка описывает, как дать другому AI-агенту (например, агенту в другой вкладке OpenCode) доступ к открытому терминалу SmarTTY через MCP. Сам MCP-сервер уже работает внутри окна SmarTTY; MCP-клиент запускает только stdio-мост `SmarTTY.exe --mcp-bridge`.

## 1. Подготовить SmarTTY

- Окно SmarTTY с нужным терминалом уже запущено.
- В **Tools → Settings → Common Settings → AI agent access (MCP)** стоит галочка **Allow AI agents on this computer to inspect and control terminals (MCP server)**.
- В строке состояния видно `AI: access enabled`.
- Кнопка **Stop AI** не нажата.

Подробное описание доступа, безопасности и всех инструментов — в [docs/mcp.md](mcp.md).

## 2. Один раз подключить MCP-сервер к OpenCode

В глобальный конфиг OpenCode (`~/.config/opencode/opencode.json` или `opencode.jsonc`; на Windows обычно `C:\Users\Alex\.config\opencode\opencode.json`) добавить сервер `smartty` в `mcp.servers`:

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "servers": {
      "smartty": {
        "type": "local",
        "command": [
          "C:\\Users\\Alex\\Desktop\\SmarTTY\\bin\\Release\\net10.0-windows\\SmarTTY.exe",
          "--mcp-bridge"
        ],
        "protocol": "legacy"
      }
    }
  }
}
```

Если конфиг уже существует, добавьте в него только `smartty`, сохранив остальные настройки. Путь к `SmarTTY.exe` укажите свой: для single-file сборки это опубликованный `SmarTTY.exe`, для сборки из репозитория — `bin\Release\net10.0-windows\SmarTTY.exe`.

В OpenCode V2 конфигурация применяется без перезапуска; если инструменты не появились, выполните `/reload`. Проверить состояние сервера можно через `/mcps` или `opencode mcp list`.

Для OpenCode также можно добавить сервер командой:

```powershell
opencode mcp add smartty --global -- "C:\Users\Alex\Desktop\SmarTTY\bin\Release\net10.0-windows\SmarTTY.exe" --mcp-bridge
```

После этого при необходимости добавьте `"protocol": "legacy"` в запись `smartty` в конфиге.

Другие MCP-клиенты (Claude Desktop, Cursor, VS Code и т. п.) настраиваются по той же схеме: запускать `SmarTTY.exe --mcp-bridge` как локальный stdio MCP-сервер. Пример конфигурации для них — в [docs/mcp.md](mcp.md#подключение-mcp-клиента).

## 3. Что написать другому агенту в другой вкладке

Готовый текст для вставки в чат:

```text
У тебя должен быть доступен MCP-сервер `smartty` (SmarTTY).
SmarTTY уже запущен на этом компьютере, доступ AI agent access (MCP) в нём включён.
Не запускай SmarTTY заново и не трогай настройки/Stop AI — просто используй MCP-инструменты сервера `smartty`:
list_terminals, get_terminal_snapshot, get_scrollback, wait_for_output, wait_for_idle, send_text, send_key, run_command.

Задача: подключись к нужному открытому терминалу и начни в нём работать.

Порядок действий:
1. Вызови `list_terminals`. Выбери активный терминал (`active: true`) или нужный по заголовку; запомни его `terminal_id`.
2. Вызови `get_terminal_snapshot` для этого `terminal_id` и посмотри текущий экран, каталог, тип терминала и `at_prompt`.
3. Для обычных команд используй `run_command` (одна строка, при необходимости `timeout_ms` 10000–60000). Команда набирается видимо в терминале, после чего вернётся `output`, `timed_out` и для Smart Terminal `failed`.
4. Для интерактивных программ, многострочного ввода или если `run_command` недоступен (полноэкранная программа, устройство, HEX-режим) используй `send_text` и `send_key`; для ожидания вывода — `wait_for_idle` или `wait_for_output`.
5. После выполнения команды проверяй результат через `get_terminal_snapshot`/`get_scrollback`.
6. Если получил ошибку `-32001`, «Unknown terminal_id» или терминал занят — не выдумывай результат, сообщи мне ошибку и текущий список терминалов.

Правила безопасности:
- Все твои действия видны на реальном экране SmarTTY.
- Не выполняй разрушительные/необратимые команды (удаление, перезагрузка, изменение конфигов, установка пакетов) без моего явного подтверждения.
- Не запускай два `run_command` одновременно в одной вкладке.
- Если инструменты `smartty` не видны — сообщи мне, что MCP-сервер не подключён.
```

В OpenCode V2 при включённом Code Mode инструменты MCP сгруппированы по имени сервера (обычно доступны как `smartty.list_terminals`, `smartty.run_command` и т. п., либо как `smartty_*` вне Code Mode); сами имена инструментов — `list_terminals`, `get_terminal_snapshot`, `get_scrollback`, `wait_for_output`, `wait_for_idle`, `send_text`, `send_key`, `run_command`.

## 4. Проверка

- В строке состояния SmarTTY появляется `AI: agent connected`, затем `AI: working - <инструмент>` (например, `AI: working - run_command`).
- В терминале видно набранную команду и её вывод.
- Если другой агент сообщает, что инструментов `smartty` нет — проверьте глобальный конфиг OpenCode, `/mcps` и при необходимости выполните `/reload`.
- Если инструмент возвращает JSON-RPC ошибку `-32001` — окно SmarTTY не запущено, галочка **AI agent access (MCP)** выключена или нажат **Stop AI**.
- Если возвращается «Unknown terminal_id» — вкладка закрыта или перезапущена; нужно снова вызвать `list_terminals`.
- Одновременные запросы разных агентов к одному терминалу могут конфликтовать: `run_command` в одной вкладке выполняется только один за раз, а оба агента видят реальный экран SmarTTY. Для параллельной работы используйте разные вкладки или координируйте действия.
