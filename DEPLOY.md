# Размещение SmartHome IoT Hub на облачном хостинге

Проект полностью подготовлен к деплою в Docker-контейнере с автоматическим HTTPS, поддержкой переменной `DATABASE_URL` (формат `postgres://...`), динамического `PORT` и `ForwardedHeaders` (для корректной работы Cookie-авторизации, SignalR WebSockets и QR-кода).

---

## Шаг 0. Выложите папку `SmartHome` в GitHub

Выполните в PowerShell внутри `D:\antigravity\SmartHome`:

```powershell
cd D:\antigravity\SmartHome
git init
git add .
git commit -m "Initial SmartHome IoT Hub"
git branch -M main
git remote add origin https://github.com/<ваш-логин>/smarthome-iot-hub.git
git push -u origin main
```

---

## Вариант 1. Render.com (Бесплатный HTTPS + PostgreSQL за 3 минуты)

В корне проекта уже лежит готовый Blueprint-файл **`render.yaml`** — он автоматически поднимет и веб-сервер (из `Dockerfile`), и базу данных PostgreSQL, и свяжет их через `DATABASE_URL`.

1. Зарегистрируйтесь на **https://render.com** (через GitHub).
2. Нажмите **New → Blueprint** и выберите ваш репозиторий `smarthome-iot-hub`.
3. Render сам прочитает `render.yaml` и предложит создать два ресурса:
   - `smarthome-db` (PostgreSQL, план Free)
   - `smarthome-iot-hub` (Docker Web Service, план Free)
4. Нажмите **Apply** — через ~3–5 минут сайт будет доступен по бесплатному HTTPS-адресу:
   `https://smarthome-iot-hub.onrender.com`
5. При первом запуске миграции EF Core и 2 учетные записи (`admin` / `Admin123!`, `family` / `Family123!`) создадутся автоматически!

> **Совет по БД Free-плана Render:** бесплатная БД на Render удаляется через 30 дней. Если нужна бесплатная PostgreSQL навсегда, создайте базу на **https://neon.tech** (бесплатно, без карты), скопируйте строку `postgresql://...` и вставьте её в переменную `DATABASE_URL` в настройках сервиса Render.

---

## Вариант 2. Amvera.ru (Российский облачный хостинг, работает без зарубежной карты)

В корне уже готов файл **`amvera.yml`**.

1. Зайдите на **https://cloud.amvera.ru**.
2. Создайте проект **PostgreSQL** (выберите PostgreSQL 16/18) — запомните хост, порт, логин, пароль и имя базы.
3. Создайте проект **Приложение** → привяжите ваш GitHub-репозиторий (или отправьте через `git push amvera main`).
4. В разделе **Переменные** добавьте переменную `DATABASE_URL`:
   `postgres://<пользователь>:<пароль>@<хост-бд>:5432/<имя-бд>`
5. Нажмите **Собрать** → в разделе **Домены** включите бесплатный HTTPS-домен `https://<ваш-проект>.amvera.io`.

---

## Вариант 3. Любой VPS (Timeweb Cloud / Beget / Selectel) в 1 команду

На сервере с установленным Docker:

```bash
git clone https://github.com/<ваш-логин>/smarthome-iot-hub.git
cd smarthome-iot-hub
POSTGRES_PASSWORD=ПридумайтеСложныйПароль docker compose up -d --build
```

Сайт запустится на порту `8080` вместе с PostgreSQL 18. Для HTTPS привяжите домен через Nginx / Caddy (reverse proxy на `localhost:8080` с поддержкой WebSockets для SignalR `/hubs/smarthome`).

---

## Что работает на облачном HTTPS-хостинге с реальными устройствами?

- ✅ **Web Bluetooth («Найти рядом по Bluetooth»)** на Android (Chrome) и ноутбуках (Chrome/Edge) — потому что сайт работает по настоящему **HTTPS**!
- ✅ **QR-код в шапке («📱 На телефоне»)** автоматически генерируется на ваш публичный `https://...` домен.
- ✅ **Датчики погоды** (Open-Meteo Live) и любые внешние JSON API.
- ✅ **Физические датчики ESP32 / Arduino / Raspberry Pi** — отправка телеметрии на `POST https://<ваш-домен>/api/ingest/telemetry` с заголовком `X-Sensor-Key`.
- ✅ **Облачный MQTT-брокер** (например, бесплатный **HiveMQ Cloud** с TLS на порту `8883`) — любые устройства дома подключаются к брокеру, а хаб в облаке управляет ими и принимает показания.
- ℹ️ *Примечание:* локальный автопоиск роутера (`192.168.x.x`) доступен только при запуске хаба внутри домашней Wi-Fi сети, а в облаке устройства подключаются через MQTT, Webhook или Bluetooth.
