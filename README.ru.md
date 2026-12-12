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
      # Хост, который видят пользователи и docker pull; REGISTRY_URL остаётся внутренним.
      # REGISTRY_PUBLIC_HOST: registry.example.com:5000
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

В этом примере реестр не опубликован на хост. Чтобы загружать образы с других машин через `docker pull`, отдельно опубликуйте и защитите реестр, а в `REGISTRY_PUBLIC_HOST` укажите адрес, доступный клиентским машинам. `REGISTRY_URL` оставьте внутренним адресом реестра для backend и skopeo.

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
2. Если в нём несколько образов, выберите образ для загрузки.
3. Проверьте предложенные путь в реестре и метки.
4. При необходимости добавьте свои метки.
5. Нажмите **«Загрузить»**.

Исходный реестр, включая порт, удаляется из ссылок в архиве. Например, `registry.example:5000/team/backend:stable` преобразуется в репозиторий `team/backend` с меткой `stable` в целевом реестре.

После загрузки нажмите на метку, чтобы скопировать команду:

```bash
docker pull registry.example.com/team/backend:2026.12.11
```

## Настройка

| Переменная | Описание | По умолчанию |
|---|---|---|
| `REGISTRY_URL` | Базовый URL upstream Registry v2. Должен быть абсолютным `http(s)` URL с host и необязательным портом; userinfo, path, query и fragment отклоняются при старте. Его authority используется для каталога, удаления, skopeo и auth-файла. | `http://registry:5000` |
| `REGISTRY_PUBLIC_HOST` | Host или `host:port`, который показывается в UI и используется в командах `docker pull`. Не должен содержать scheme, path, query или userinfo. Не влияет на backend-запросы и auth-файл. | Authority из `REGISTRY_URL` |
| `REGISTRY_USER` | Необязательное имя пользователя для Basic-аутентификации. | Пусто |
| `REGISTRY_PASSWORD` | Пароль для upstream-реестра. | Пусто |
| `APP_PASSWORD` | Пароль для веб-интерфейса. Пустое значение отключает аутентификацию и не рекомендуется. | Пусто |
| `ENABLE_DELETE` | Разрешает удаление манифеста по digest после предпросмотра всех связанных меток. **Все перечисленные метки удаляются вместе с манифестом.** | `false` |
| `MAX_UPLOAD_GB` | Максимальный размер входного архива в ГиБ. Десятичный разделитель — `.`. | `5` |
| `MAX_EXPANDED_UPLOAD_GB` | Максимальный размер после распаковки gzip. Для `manifest.json` дополнительно действует лимит 16 МиБ. | `4 × MAX_UPLOAD_GB` |
| `MAX_UPLOAD_TAGS` | Максимальное количество целевых меток за одну загрузку (1–1000). | `20` |
| `UPLOAD_TIMEOUT_SECONDS` | Deadline чтения архива и загрузки, включая приём архива и все копирования skopeo, в секундах (1–86400). Передаётся в skopeo как `--command-timeout`. | `7200` |
| `UPLOAD_TMPDIR` | Каталог для потоковых файлов inspect/upload, auth-файла и `skopeo --tmpdir`. Создаётся при старте, если отсутствует. | Системный temp-каталог (`/tmp` в контейнере) |
| `REGISTRY_TLS_VERIFY` | Проверять сертификат реестра при загрузке через skopeo. | `false` |
| `DEFAULT_LANGUAGE` | Начальный язык UI: `ru`, `en`, `de`, `es` или `zh`. | `ru` |
| `SKOPEO_PATH` | Путь к исполняемому файлу skopeo. | `skopeo` (`/usr/bin/skopeo` в контейнере) |

Внутри контейнера приложение слушает порт **8000**.

### Существующий реестр и Docker-сети

Файл `docker-compose.yml` в репозитории содержит только сервис UI. Его hostname `registry:5000` должен разрешаться в существующий реестр в той же Docker-сети. Настройте external network/alias или замените `REGISTRY_URL` на фактический адрес.

Пример для реестра, который уже работает в другом Compose-проекте:

```yaml
services:
  tar2registry:
    networks:
      - default
      - registry-net
    environment:
      REGISTRY_URL: http://registry:5000
      REGISTRY_PUBLIC_HOST: registry.example.com:5000

networks:
  registry-net:
    external: true
    name: existing-registry-network
```

Во внешней сети должен быть контейнер, доступный как `registry` (или укажите его фактическое имя в `REGISTRY_URL`). `REGISTRY_PUBLIC_HOST` необязателен: без него UI показывает authority из `REGISTRY_URL`.

Если реестр работает непосредственно на Docker-хосте, там, где это поддерживается, можно использовать host-сеть:

```yaml
network_mode: host
environment:
  REGISTRY_URL: http://localhost:5000
```

## Временное хранилище

Endpoints inspect и upload потоково пишут multipart-файл непосредственно в один временный tar в `UPLOAD_TMPDIR` и не держат вторую backend-копию. Skopeo использует тот же каталог для рабочих файлов и может распаковывать там gzip-содержимое.

Свободное место следует рассчитывать консервативно:

```text
размер сжатой загрузки + размер распакованного архива + рабочее пространство skopeo
```

При значениях по умолчанию худший случай превышает `MAX_UPLOAD_GB + MAX_EXPANDED_UPLOAD_GB` (например, более 25 ГиБ), плюс запас. Для больших образов подключите к настроенному каталогу достаточно большой volume:

```yaml
environment:
  UPLOAD_TMPDIR: /tmp
volumes:
  - upload-tmp:/tmp
```

Чтение архивов и загрузки обрабатываются по одной операции. Named volume не требует ручной настройки прав; каталог на хосте при bind mount должен быть доступен для записи non-root пользователю контейнера. По истечении deadline дерево процесса skopeo останавливается, и приложение дожидается его завершения перед очисткой; если процесс не остановится, ошибка записывается в лог, а новые загрузки остаются заблокированы до перезапуска.

## Безопасность

- Встроенный HTTP-listener не обеспечивает TLS. Для удалённого доступа используйте **HTTPS reverse proxy**.
- Задайте надёжный `APP_PASSWORD`; пустое значение оставляет UI и API без аутентификации.
- Учётные данные реестра читаются из переменных окружения и передаются в skopeo через временный auth-файл.
- `REGISTRY_TLS_VERIFY=false` отключает проверку сертификата **только для загрузки через skopeo**. Запросы каталога и удаления по-прежнему используют обычную платформенную проверку TLS. Рекомендуется использовать валидные сертификаты и частный CA.
- Адрес в командах pull берётся из `REGISTRY_PUBLIC_HOST`, а если он не задан — из `REGISTRY_URL`. Если это внутреннее DNS-имя Docker-сети, клиенты вне неё не смогут напрямую использовать эти команды.

## Ограничения

- Поддерживаются только архивы `docker save` с `manifest.json`; OCI-архивы не поддерживаются.
- Multi-image архивы (`docker save imageA imageB`) поддерживаются выбором одного образа в UI; API принимает `sourceIndex` и передаёт в skopeo `docker-archive:<path>:@<index>`. Одна загрузка по-прежнему публикует один выбранный образ.
- При загрузке нескольких меток каждая метка копируется отдельно. Частичная ошибка возвращает HTTP `207` со списками `succeededTags` и `failedTags` по каждой метке; UI показывает предупреждение, сохраняет форму для повтора и обновляет каталог. Общий deadline загрузки по-прежнему действует на всю операцию.
- Пагинация выполняется и для каталога, и для `/tags/list`, включая относительные и абсолютные `Link` того же origin. Ссылки на другой origin, некорректные ссылки, циклы и более 1000 страниц считаются ошибкой upstream; Basic-учётные данные никогда не отправляются за пределы настроенного реестра.
- Удаление выполняется как **удаление манифеста по digest**, а не изолированное удаление метки. Перед подтверждением показываются digest и все связанные метки; манифест удаляется вместе с перечисленными метками. Перед удалением ожидаемый digest и набор связанных меток проверяются повторно, чтобы обнаружить изменения после предпросмотра. Перед построением набора aliases читаются все страницы списка меток; сбой любой страницы отменяет предпросмотр, а не возвращает неполный список. Место освобождается только после garbage collection реестра.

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

Текущие заметки ревью и оставшиеся исправления собраны в [docs/review-2026-12-12.md](docs/review-2026-12-12.md).

Push в `main` запускает GitHub Actions и публикует `ghcr.io/leg501/tar2registry` с метками `latest` и SHA коммита.

## API

| Метод | Endpoint | Назначение |
|---|---|---|
| `GET` | `/healthz` | Проверка работоспособности |
| `GET` | `/api/catalog` | Репозитории и метки |
| `POST` | `/api/inspect` | Чтение RepoTags из архива |
| `POST` | `/api/upload` | Загрузка архива через skopeo; `sourceIndex` выбирает образ в multi-image архиве |
| `GET` | `/api/delete/preview` | Digest и все связанные метки для удаления (если включено) |
| `POST` | `/api/delete` | Удаление манифеста, если включено; требует `expectedDigest` и полный список aliases из preview |

## Лицензия

[MIT](LICENSE)
