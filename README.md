# SmartHome IoT Hub — Система «Умный дом» для реальных устройств с визуальным конструктором сценариев (аналог Node-RED / Home Assistant)

Веб-приложение на **ASP.NET Core MVC (.NET 10, C#)** + **PostgreSQL 18** + **MQTTnet** + **SignalR** + **ClosedXML** без фальшивых устройств и симуляторов.

## Реальные протоколы и интеграции (`SmartHome.DeviceGateway`)
- **Shelly (Gen1 / Gen2 RPC)** — `/rpc/Switch.Set`, `/relay/{ch}`, чтение реальной мощности `apower`.
- **Tasmota (Wi-Fi HTTP)** — `/cm?cmnd=Power`, `Dimmer`, `Status`.
- **ESPHome (REST Web Server)** — `POST /{domain}/{entityId}/turn_on|turn_off`.
- **MQTT (`MQTTnet`)** — подключение к реальному брокеру (Mosquitto / Zigbee2MQTT / EMQX / HiveMQ), публикация команд и подписка на топики датчиков.
- **HTTP / REST Webhook** — произвольные `GET/POST/PUT` URL, Bearer-токен, шаблоны JSON.
- **Wake-on-LAN** — отправка реального UDP Magic Packet (102 байта) на MAC-адрес.
- **TCP / ICMP Ping** — мониторинг доступности сетевых узлов (роутер, NAS, ПК, камеры).
- **Сканер локальной сети (LAN Discovery)** — поиск реальных хостов по портам `80`, `1883`, `6053`, `8123`, `502` с определением типа устройства.
- **Прием телеметрии реальных датчиков**:
  - `HttpPoll` — периодический HTTP/HTTPS JSON опрос по `JsonPath` (Shelly, Tasmota, Open-Meteo и т.д.).
  - `MQTT` — подписка на реальный топик брокера.
  - `Webhook` — прием от ESP32 / Arduino / Raspberry Pi по `POST /api/ingest/telemetry` с заголовком `X-Sensor-Key`.

## Оптимизация хранения: PostgreSQL vs HTTP Cookies
- **PostgreSQL 18 (`smarthome_db`)** хранит только критические доменные данные: `users`, `user_device_permissions`, `rooms`, `devices`, `light_groups`, `sensors`, `sensor_readings` (с дедупликацией неизменных значений и TTL-очисткой), `energy_metrics` (с TTL), `automation_scenarios`, `system_events` (единая таблица событий и тревог без дублирования строк уведомлений на каждого пользователя), `security_states`, `hub_settings`.
- **HTTP Cookie (`sh_prefs`)** хранит легкие пользовательские настройки без записи в БД: тема (`dark`/`light`, применяется сервером SSR без мерцания), свернутость меню, выбранная комната, период графиков (`24ч`/`3д`/`7д`), настройки уведомлений и метка прочтения `lastNotifReadAt`.

## Запуск
```powershell
dotnet run --project SmartHome.Web --urls http://localhost:5080
```
- Веб-интерфейс: `http://localhost:5080`
- REST API (Swagger): `http://localhost:5080/swagger`
- Проверка здоровья: `http://localhost:5080/health`

## Автотесты
```powershell
dotnet test SmartHome.slnx
```
