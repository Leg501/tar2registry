# tar2registry

[English](README.md) | **Русский**

[![Сборка](https://github.com/Leg501/tar2registry/actions/workflows/build.yml/badge.svg)](https://github.com/Leg501/tar2registry/actions/workflows/build.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512bd4)](https://dotnet.microsoft.com/)
[![Лицензия: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

Небольшой веб-интерфейс для приватного **Docker Registry v2**: просмотр репозиториев и меток, копирование команд `docker pull` и загрузка образов из архивов `docker save` прямо в браузере — **без Docker-демона на сервере**.

Проект рассчитан на офлайн-доставку образов: образ собирается на одной машине, tar-архив переносится в изолированную сеть и публикуется в локальный реестр через [skopeo](https://github.com/containers/skopeo).

![Веб-интерфейс tar2registry](docs/screenshot.png)

## Возможности

- **Каталог образов** с пагинацией реестра, живым фильтром и прокруткой списка меток.
- **Загрузка tar и tar.gz** с автоматическим определением пути и меток из `manifest.json`.
- **Несколько целевых меток** для одного загружаемого образа.
- **Прогресс загрузки**, включая этап отправки в реестр на сервере.
- **Необязательный пароль на вход** и Basic-аутентификация для upstream-реестра.
- Интерфейс на **русском, английском, немецком, испанском и китайском** языках.
- Необязательное удаление манифестов, по умолчанию выключено.
- Один non-root контейнер с endpoint `/healthz`.

## Быстрый запуск

> Приложению нужен существующий Registry v2. Пример ниже запускает реестр без аутентификации, доступный только внутри Compose-сети, а веб-интерфейс защищает паролем.

Создайте `docker-compose.yml`:

```yaml
services:
  registry:
    image: registry:2
    restart: unless-stopped
    volumes:
      - registry-data:/var/lib/registry

  tar2registry:
    image: ghcr.io/leg501/tar2registry:latest
    restart: unless-stopped
    depends_on:
      - registry
    ports:
      - "5001:8000"
    environment:
      REGISTRY_URL: http://registry:5000
      APP_PASSWORD: ${APP_PASSWORD:?Задайте APP_PASSWORD в .env}
      ENABLE_DELETE: "false"
    volumes:
      - upload-tmp:/tmp

volumes:
  registry-data:
  upload-tmp:
```

Рядом создайте `.env`:

```dotenv
APP_PASSWORD=замените-на-надёжный-пароль
```

Запустите сервисы:

```bash
docker compose up -d
```

Откройте **http://localhost:5001**, войдите и загрузите архив `docker save`.

В этом примере реестр не опубликован на хост. Чтобы загружать образы с других машин через `docker pull`, отдельно опубликуйте и защитите реестр, а в `REGISTRY_URL` укажите адрес, доступный клиентским машинам.

## Загрузка образа

Сохраните образ на машине с Docker:

```bash
docker save --output backend.tar registry.example.com/team/backend:2026.12.11
```

Также поддерживается gzip-сжатие:

```bash
docker save registry.example.com/team/backend:2026.12.11 | gzip > backend.tar.gz
```

В веб-интерфейсе:

1. Выберите архив.
2. Проверьте предложенные путь в реестре и метки.
3. При необходимости добавьте свои метки.
4. Нажмите **«Загрузить»**.

Исходный реестр, включая порт, удаляется из ссылок в архиве. Например, `registry.example:5000/team/backend:stable` преобразуется в репозиторий `team/backend` с меткой `stable` в целевом реестре.

После загрузки нажмите на метку, чтобы скопировать команду:

```bash
docker pull registry.example.com/team/backend:2026.12.11
```

## Настройка

| Переменная | Описание | По умолчанию |
|---|---|---|
| `REGISTRY_URL` | URL upstream Registry v2. Его host и порт также используются в командах pull, показанных в UI. | `http://registry:5000` |
| `REGISTRY_USER` | Необязательное имя пользователя для Basic-аутентификации. | Пусто |
| `REGISTRY_PASSWORD` | Пароль для upstream-реестра. | Пусто |
| `APP_PASSWORD` | Пароль для веб-интерфейса. Пустое значение отключает аутентификацию и не рекомендуется. | Пусто |
| `ENABLE_DELETE` | Разрешает удаление манифеста по digest. **Могут быть затронуты все метки, ссылающиеся на этот манифест.** | `false` |
| `MAX_UPLOAD_GB` | Максимальный размер входного архива в ГиБ. Десятичный разделитель — `.`. | `5` |
| `REGISTRY_TLS_VERIFY` | Проверять сертификат реестра при загрузке через skopeo. | `false` |
| `DEFAULT_LANGUAGE` | Начальный язык UI: `ru`, `en`, `de`, `es` или `zh`. | `ru` |
| `SKOPEO_PATH` | Путь к исполняемому файлу skopeo. | `skopeo` (`/usr/bin/skopeo` в контейнере) |

Внутри контейнера приложение слушает порт **8000**.

### Существующий реестр и Docker-сети

Файл `docker-compose.yml` в репозитории содержит только сервис UI. Его hostname `registry:5000` должен разрешаться в существующий реестр в той же Docker-сети. Настройте external network/alias или замените `REGISTRY_URL` на фактический адрес.

Если реестр работает непосредственно на Docker-хосте, там, где это поддерживается, можно использовать host-сеть:

```yaml
network_mode: host
environment:
  REGISTRY_URL: http://localhost:5000
```

## Временное хранилище

Для загрузки требуется существенно больше свободного места, чем размер архива:

- multipart-буфер и итоговый временный tar могут существовать одновременно;
- gzip-содержимое распаковывается во время обработки;
- skopeo создаёт дополнительные временные файлы в настроенном временном каталоге.

Для больших образов подключите к `/tmp` достаточно большой доступный для записи volume:

```yaml
volumes:
  - upload-tmp:/tmp
```

Загрузки обрабатываются по одной. Volume должен быть доступен для записи non-root пользователю контейнера.

## Безопасность

- Встроенный HTTP-listener не обеспечивает TLS. Для удалённого доступа используйте **HTTPS reverse proxy**.
- Задайте надёжный `APP_PASSWORD`; пустое значение оставляет UI и API без аутентификации.
- Учётные данные реестра читаются из переменных окружения и передаются в skopeo через временный auth-файл.
- `REGISTRY_TLS_VERIFY=false` отключает проверку сертификата **только для загрузки через skopeo**. Запросы каталога и удаления по-прежнему используют обычную платформенную проверку TLS. Рекомендуется использовать валидные сертификаты и частный CA.
- Адрес из `REGISTRY_URL` показывается в командах pull. Если это внутреннее DNS-имя Docker-сети, клиенты вне неё не смогут напрямую использовать эти команды.

## Ограничения

- Поддерживаются только архивы `docker save` с `manifest.json`; OCI-архивы не поддерживаются.
- Используйте архивы с **одним образом**. Multi-image архивы от `docker save imageA imageB` пока не поддерживаются.
- При загрузке нескольких меток ошибка на позднем этапе может оставить ранее отправленные метки в реестре. После ошибки проверьте каталог.
- Пагинация реализована для каталога, но пока не для списка меток.
- Удаление выполняется как **удаление манифеста по digest**, а не изолированное удаление метки. Другие метки с тем же digest также могут быть удалены. Место освобождается только после garbage collection реестра.

## Разработка

Требования: **.NET 10 SDK**, **skopeo** и доступный Registry v2.

```bash
REGISTRY_URL=http://localhost:5000 \
ASPNETCORE_URLS=http://localhost:5080 \
dotnet run --project src/Tar2Registry/Tar2Registry.csproj
```

Откройте `http://localhost:5080`.

Локальная сборка контейнера:

```bash
docker build -t tar2registry .
```

Push в `main` запускает GitHub Actions и публикует `ghcr.io/leg501/tar2registry` с метками `latest` и SHA коммита.

## API

| Метод | Endpoint | Назначение |
|---|---|---|
| `GET` | `/healthz` | Проверка работоспособности |
| `GET` | `/api/catalog` | Репозитории и метки |
| `POST` | `/api/inspect` | Чтение RepoTags из архива |
| `POST` | `/api/upload` | Загрузка архива через skopeo |
| `POST` | `/api/delete` | Удаление манифеста, если включено |

## Лицензия

[MIT](LICENSE)
