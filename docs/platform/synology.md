# Synology Container Manager и сертификат Let's Encrypt в DSM

В режиме `RELAY_TLS_MODE=proxy` сертификат и его закрытый ключ остаются в DSM. Браузер и Windows Relay открывают один адрес, например `https://relay.example.com`. Обратный прокси DSM принимает HTTPS и WebSocket на порту 443, затем передаёт HTTP на `127.0.0.1:18080` того же NAS. Контейнер Web раздаёт интерфейс и проксирует API. Импортировать корневой сертификат Caddy в Windows не требуется.

Если нужен встроенный HTTPS без обратного прокси, используйте [обычную установку](install.md#1-подготовить-сервер).

**Если образы уже собраны с `-p relay`, а проект `verse-relay` выдаёт `failed to read dockerfile`**, сохраните имя проекта и `.env`. Переходите к [запуску готовых образов](#запуск-готовых-образов). Для этого достаточно [файла для Container Manager](../../infrastructure/synology/docker-compose.yml).

## 1. Выберите имя и порты

Замените `relay.example.com` своим доменом. Проверьте, что сертификат в DSM покрывает это имя. Используйте отдельное имя без пути вроде `/relay`.

Windows Relay принимает публичные и частные адреса. Если домен уже доступен с игрового ПК по HTTPS, менять DNS не нужно. Чтобы проверить маршрут, выполните в PowerShell на игровом ПК команды ниже. Подставьте свой домен и порт.

```powershell
Resolve-DnsName relay.example.com
Test-NetConnection relay.example.com -Port 443
curl.exe --noproxy "*" -fsS https://relay.example.com/ready
```

После запуска проекта и настройки правила DSM последний запрос должен вернуть `{"status":"ready"}`. Если домен указывает на внешний IPv4 вашего роутера, для доступа из домашней сети может понадобиться NAT loopback. Удаление фильтра в Relay не меняет маршрутизацию. Оставьте порт 18080 доступным только на самом NAS. Ограничьте доступ к HTTPS доверенными устройствами.

## 2. Подготовьте проект

Нужны Container Manager с Compose v2, SSH и OpenSSL. В примерах используется отдельная команда `docker-compose`, доступная на Synology. Проверьте версию и каталог по SSH.

```sh
sudo docker-compose version
cd /volume1/docker/verse-relay
pwd
ls -l Dockerfile .dockerignore compose.yaml infrastructure/synology/docker-compose.yml
```

Если на вашей версии DSM установлен только плагин Compose v2, используйте `sudo docker compose` вместо `sudo docker-compose`. Ошибка `unknown shorthand flag: 'p' in -p` у `docker compose` означает, что Docker CLI не распознал подкоманду Compose. В этом случае используйте команды через дефис.

Путь в примерах соответствует каталогу `/docker/verse-relay` в File Station. После распаковки архива проверьте, не оказались ли исходники во вложенной папке. Для сборки нужен корень репозитория с файлами из команды выше и каталогами `apps`, `docs`, `infrastructure` и `third_party`.

### Первая установка

```sh
cd /volume1/docker/verse-relay
sh infrastructure/init-env.sh --proxy relay.example.com
```

Скрипт создаёт закрытый `.env` с паролями, секретом Better Auth и ключом первого администратора. Сохраните резервную копию. Чтобы поменять порты, сразу при создании укажите их после домена. Например, `--proxy relay.example.com 18081 10443` задаёт HTTP на 127.0.0.1:18081 и внешний адрес `https://relay.example.com:10443`.

### Переход с установленного сервера

Дождитесь отправки очереди Relay, остановите запись и сделайте [резервную копию](install.md#обновление-и-резервные-копии). Сохраните имя проекта, тома и прежний `.env`. Обновите исходники, включая `.dockerignore`, `Dockerfile`, `compose.yaml` и каталог `infrastructure`. В существующем `.env` добавьте или замените только следующие строки.

```dotenv
RELAY_TLS_MODE=proxy
RELAY_HOST=relay.example.com
RELAY_BIND=127.0.0.1
RELAY_PORT=18080
RELAY_ORIGIN=https://relay.example.com
```

`RELAY_PORT` задаёт локальный порт NAS. В `RELAY_ORIGIN` укажите адрес из браузера без пути, завершающего слеша и стандартного порта 443. С другим `RELAY_BIND` контейнер Web в режиме proxy откажется запускаться. Для возврата к встроенному HTTPS восстановите прежние параметры и задайте `RELAY_TLS_MODE=internal`.

## 3. Соберите и запустите

| Этап | Файл | Имя в примере |
|---|---|---|
| Сборка по SSH | [compose.yaml](../../compose.yaml) из корня исходников | `-p relay` задаёт префикс образов |
| Запуск в DSM | [docker-compose.yml](../../infrastructure/synology/docker-compose.yml) без секций `build` | `verse-relay` задаёт имя проекта, сети и томов |

### Сборка по SSH

Выполните из корня исходников рядом с `.env`. Если уже собрали эту версию с `-p relay` по старой инструкции, повторная сборка не нужна.

```sh
sudo docker-compose -p relay -f compose.yaml config --quiet
sudo docker-compose -p relay -f compose.yaml build api web
```

### Запуск готовых образов

1. Проверьте, что оба образа есть на том же NAS.

   ```sh
   sudo docker image inspect relay-api:local relay-web:latest --format '{{.RepoTags}}'
   ```

   Если образы называются `verse-relay-api:local` и `verse-relay-web:latest`, укажите `RELAY_IMAGE_PREFIX=verse-relay` в `.env`. Для стандартной сборки с `-p relay` оставьте переменную незаданной. При отсутствии образов проверьте `sudo docker image ls` и выполните сборку выше.

2. Откройте **Container Manager → Проект**. Для уже созданного проекта откройте редактор YAML и замените прежнюю копию `compose.yaml` содержимым [файла для DSM](../../infrastructure/synology/docker-compose.yml). Сохраните собственные изменения, если они были. **Сохраните прежнее имя проекта**, чтобы подключить те же тома PostgreSQL и Caddy. Удалять проект или тома не требуется.

   Для нового проекта положите этот файл под именем `docker-compose.yml` рядом с `.env`. При установке из корня исходников можно скопировать его командой ниже. Если там уже есть старый YAML, сохраните его копию и проверьте свои изменения перед заменой.

   ```sh
   cp -i infrastructure/synology/docker-compose.yml docker-compose.yml
   ```

   Создайте проект `verse-relay` в каталоге `/docker/verse-relay` и выберите этот `docker-compose.yml`. Web Station не требуется. Для запуска достаточно `.env` и `docker-compose.yml`. Закрытый файл `.env` должен находиться в каталоге проекта DSM. Не вставляйте секреты в редактор YAML.

3. Проверьте файл в каталоге проекта. Если ваше имя проекта отличается, подставьте его вместо `verse-relay`.

   ```sh
   sudo docker-compose -p verse-relay -f docker-compose.yml config --quiet
   sudo docker-compose -p verse-relay -f docker-compose.yml config --images
   ```

   При стандартной сборке ожидаются `postgres:16-alpine`, `relay-api:local` и `relay-web:latest`. Образ API используют три сервиса. Примените изменения в DSM и запустите проект. При первом запуске Docker может загрузить PostgreSQL. Успешная миграция завершает работу со статусом `Exited (0)`.

4. Проверьте состояния контейнеров.

   ```sh
   sudo docker-compose -p verse-relay -f docker-compose.yml ps -a
   ```

Указывайте `-f docker-compose.yml` явно. Если в каталоге также есть `compose.yaml`, Compose может выбрать его по умолчанию и снова запустить сборку.

### Если BuildKit не нашёл Dockerfile

У старого файла с `build.context: .` путь к `Dockerfile` отсчитывается от каталога Compose. Если с именем `relay` сборка по SSH прошла, а в DSM появляется `[verse-relay-web internal] load build definition`, DSM пытается собрать ещё один набор образов. Проверьте, что в активном YAML проекта нет секций `build`. Путь `/volume1/@docker/tmp/buildkit-mount…` временный, копировать туда файлы не нужно.

Если ошибку выдаёт сама сборка по SSH, проверьте каталог из шага 2, регистр имени `Dockerfile` и отсутствие расширения `.txt`. Запускайте сборку только с корневым `compose.yaml`.

### Обновление

Сохраните резервную копию БД, `.env` и тома Caddy. Обновите исходники и повторите сборку с прежним префиксом. Сверьте YAML проекта с новой версией файла для DSM. Пересоздайте контейнеры с новыми образами под прежним именем проекта. Это можно сделать из каталога проекта по SSH командой `sudo docker-compose -p verse-relay -f docker-compose.yml up -d --no-build`. Простой перезапуск старых контейнеров не меняет образы.

## 4. Настройте обратный прокси DSM

В DSM 7 откройте **Панель управления → Портал для входа → Дополнительно → Обратный прокси** и создайте правило. Названия пунктов могут различаться в зависимости от версии DSM.

| Параметр | Источник | Назначение |
|---|---|---|
| Протокол | HTTPS | HTTP |
| Имя хоста | `relay.example.com` | `127.0.0.1` |
| Порт | `443` | `18080` |

1. В пользовательских заголовках выберите **Создать → WebSocket**, чтобы DSM передавала `Upgrade` и `Connection`. Используйте HTTP/1.1 к назначению.
2. Сохраните исходный `Host` и установите `X-Forwarded-Proto` в `https`. Если DSM уже передаёт их, дублировать заголовки не нужно. Иначе задайте `Host` равным `relay.example.com` и `X-Forwarded-Proto` равным `https` с перезаписью входящих значений. Сохраняйте исходный `Origin` браузера.
3. В **Панель управления → Безопасность → Сертификат → Настройки** назначьте сертификат Let's Encrypt этому правилу. Обновлением сертификата занимается DSM.

## 5. Проверьте доступ

На NAS проверьте локальный порт, затем с игрового ПК проверьте HTTPS через DSM. Оба запроса должны вернуть `{"status":"ready"}`.

```sh
curl -fsS -H 'Host: relay.example.com' -H 'X-Forwarded-Proto: https' http://127.0.0.1:18080/ready
```

```powershell
curl.exe -fsS https://relay.example.com/ready
```

Откройте `https://relay.example.com`, [создайте администратора](install.md#3-создать-администратора) или войдите в прежнюю учётную запись. В **Обзор → Запустить демо** проверьте графики. В инструментах разработчика браузера запрос `/v1/dashboard/live` должен перейти на WebSocket со статусом 101.

В Windows Relay используйте тот же HTTPS-адрес. При смене адреса с IP на домен отзовите прежний ключ в Web, забудьте старую привязку в Relay и [привяжите устройство заново](install.md#из-windows). Если адрес не менялся, повторная привязка не нужна.

| Симптом | Что проверить |
|---|---|
| 400 с текстом Check proxy Host and X-Forwarded-Proto | Правило DSM передаёт домен из RELAY_HOST и протокол https |
| 403 при входе | RELAY_ORIGIN точно совпадает с адресом браузера, включая нестандартный порт |
| 502 | Проект запущен, назначение указывает на HTTP и порт из RELAY_PORT |
| 413 при отправке | Прокси пропускает тела запросов до 4 МиБ включительно |
| Ошибка DNS или подключения | Проверьте имя, порт и прямой доступ с игрового ПК. Relay не использует клиентский прокси браузера |
| Ошибка TLS | Сертификат в DSM доверен Windows и соответствует домену в Relay |
| HTTP 3xx или вместо кода пришла страница | Укажите в Relay конечный HTTPS-адрес без пути. Проверьте маршрутизацию POST /v1/pairings в DSM |
