<!-- Памятка пришла от разработчика Loader 21.12.2026 (лежала в Загрузках рабочего ПК).
     Это ОПИСАНИЕ ЧУЖОГО API, а не наш план: наш разбор и состояние работ — в
     docs/loader-integration.md. Полного каталога Loader 2.10.5 у нас пока нет, в поставке
     installer/loader лежит 2.8.9, поэтому клиент обязан уметь работать с обеими версиями:
     новые возможности включаются по ответу --capabilities, а не по номеру версии. -->

# Finder и Segnetics Loader Automation 2.10.5

Задача для разработчика Finder — обновить существующий процессный клиент, добавить проверку подключения и защититься от изменения адреса между проверкой и загрузкой.

## Что уже есть в Finder

- В проверенной локальной поставке Finder и Beta лежит Loader 2.8.9. Начать с `AntarusPoFinder.Core/Loader/SegneticsLoaderBackend.cs` и `LoaderContracts.cs`. Там уже реализованы запуск дочернего процесса, JSONL, идентификаторы операций, сборка, загрузка и отмена.
- В `AntarusPoFinder.Core/Loader/LoaderConnectionSettings.cs` настройки меняются через файл пользователя. Для новой ветки использовать API настроек и проверку версии. В первую очередь достаточно оставить редактирование в штатном Loader, а Finder научить читать revision и проверять подключение.
- В `AntarusPoFinder.App/Views/LoaderDialog.xaml.cs` добавить проверку связи, отображение адреса, повторное подтверждение и сброс проверенного подключения после смены файла, устройства, способа связи или настроек.
- Точки сверки — `docs/loader-integration.md`, `AntarusPoFinder.Tests/LoaderBackendTests.cs` и тесты LoaderConnection*. Существующую ветку 2.8.9 сохранить до приёмки новой версии. При недоступном API показывать явное сообщение. Исключить автоматический повтор записи старой версией.

## Комплект и запуск

Нужен **полный** каталог Segnetics Loader 2.10.5 для Windows x64, включая Automation.exe, Automation.dll, .deps.json, .runtimeconfig.json, SegneticsLoader.Core.dll, Segnetics.PlcConnection.dll, зависимости и tools. Два файла Automation из Загрузок по SHA-256 совпали с файлами этой поставки. Отдельно их недостаточно. Устанавливать версии в разные каталоги. Для сборки нужен SMLogix. Требования к режиму и локальной копии описаны в `docs/ISOLATED_SMLOGIX_PAYLOAD_ARCHITECTURE.md` комплекта.

Запускаемый файл — `SegneticsLoader.Automation.exe`. Рабочий каталог — папка EXE. Для .NET задать UseShellExecute=false, CreateNoWindow=true, перенаправить stdin, stdout и stderr. Использовать UTF-8 без BOM. Вычитывать stderr параллельно, не смешивать его с JSON. В клиенте Амперус Лаб 0.41 это реализовано в Desktop/LoaderAutomation41.cs и Desktop/LoaderWindow41.xaml.cs.

## Проверка возможностей

Вызов `SegneticsLoader.Automation.exe --capabilities` без входных данных. Проверенный ответ 2.10.5

```json
{"protocolVersion":1,"actions":["deploy","build","checkConnection","cancel"],"artifactTypes":["psl","lfs","zop","elf"],"buildArtifactTypes":["psl"],"preparations":["none","formatAndUpdateFirmware"],"events":["started","plan","progress","log","completed","failed","cancelled"],"connectionSettingsApi":1,"connectionCheckResult":1}
```

Проверять доступность запрошенной функции по ответу. Для первого этапа Finder достаточно PSL и LFS. ZOP и ELF требуют отдельной проверки состава пакета и целевой платформы. Не выдавать их за входы build. Обновление системного ПО и форматирование в обычный сценарий загрузки не включать.

## Проверка связи

1. Запустить `SegneticsLoader.Automation.exe --connection-settings`. Отправить одну строку, закрыть stdin и прочитать результат.

```json
{"schemaVersion":1,"operation":"read"}
```

2. Проверить schemaVersion=1 и ok=true. Из connection брать revision. Объект connection.settings может содержать имя пользователя и пароль в открытом виде. **Запрещено писать ответ в журнал, карточку, отчёт, техподдержку, историю команд и телеметрию.** Учитывать смену профиля USB/Ethernet, адреса и выбранного интерфейса. Не копировать старый settings.json в новую версию. Формат записи настроек в данной проверке не испытывался.
3. По нажатию «Проверить связь» запустить отдельный процесс `--stdio`. Во всех примерах ниже заменить operationId уникальным идентификатором, revision — актуальным значением, пути — абсолютными локальными путями.

```json
{"protocolVersion":1,"operationId":"finder-check-001","action":"checkConnection","expectedSettingsRevision":"REVISION"}
```

4. При completed извлечь connectionCheck.host и, если есть, connectionCheck.adapter.displayName. Метаданные адаптера также предусматривают key и identityToken. Отобразить проверенный адрес и интерфейс. Не выводить identityToken. Повторить checkConnection перед подтверждением записи и сверить host, интерфейс и revision. Перед отправкой deploy ещё раз проверить revision. Если адрес, интерфейс или revision изменились, остановиться и запросить новую проверку. Сетевой адрес сам по себе не подтверждает модель и серийный номер ПЛК.

## Сборка и загрузка

Один запуск `--stdio` на одну операцию. Один объект JSON на строку, после записи выполнить Flush. Пока операция идёт, оставлять stdin открытым для отмены.

### Компиляция PSL в LFS

```json
{"protocolVersion":1,"operationId":"finder-build-002","action":"build","artifactPath":"C:\\Work\\input.psl","outputPath":"C:\\Work\\new\\input.lfs","overwriteOutput":false}
```

Для build не отправлять preparation. Сохранить исходник, собрать рабочую копию в отдельной папке. Назначать новый путь вывода. Проверить файл на диске после completed, заголовок, размеры и CRC метаданных для поддерживаемого формата. Сохранить SHA-256 источника и результата. Если Loader сообщил другой outputPath или оставил незавершённый файл, не добавлять его в карточку. Для проектов без поддерживаемого LFS показывать ограничение компоновщика.

### Запись в ПЛК

```json
{"protocolVersion":1,"operationId":"finder-deploy-003","action":"deploy","artifactPath":"C:\\Work\\new\\input.lfs","preparation":"none","resetRetain":false,"expectedSettingsRevision":"REVISION"}
```

Для прямой загрузки PSL указать путь к проекту. Если оператор уже собрал и проверил LFS, предпочтителен именно этот файл. Перед отправкой сверить хеш с карточкой и показать оператору выбранную версию, файл, адрес, модель устройства при наличии достоверных данных. Запись только после явного подтверждения. Не считать событие completed функциональным испытанием шкафа.

### Отмена

В тот же stdin действующего процесса с исходным operationId

```json
{"protocolVersion":1,"operationId":"finder-deploy-003","action":"cancel"}
```

Дождаться cancelled, failed либо completed. Нажатие «Отмена» не означает, что запись уже прекращена. Не завершать процесс загрузки принудительно и не запускать автоматический повтор при потере связи.

## Обработка событий

| Событие | Действие Finder |
|---|---|
| started | Показать начало операции |
| plan | Показать steps, тип файла и pslBuildMode, если переданы |
| progress | Обновить percent и message |
| log | Показывать только отфильтрованные сообщения без учётных данных |
| completed | Проверить warnings, outputPath или connectionCheck по типу операции и дождаться успешного выхода процесса |
| failed | Показать error.code и очищенное error.message. error.logDirectory оставить для локальной диагностики |
| cancelled | Отметить подтверждённую отмену |

У каждой строки проверять protocolVersion и operationId. Некорректный JSON, чужой идентификатор, EOF без терминального события и ненулевой код выхода исключают статус успеха. Сразу после терминального события закрыть stdin.

## Приёмка

- Реальный Loader 2.10.5 вернул capabilities и connection.revision. Запрос build с отсутствующим входом вернул started → failed и код ARTIFACT_NOT_FOUND.
- На тестовом процессе проверены успешные ответы build, checkConnection и deploy, отмена, смена revision, неверный operationId, обрыв без результата, битый JSON и неполный LFS. Примеры с устройством являются образцами запросов, не записью реального обмена с ПЛК.
- До выпуска отдельно проверить на выделенном стенде USB и Ethernet, адрес назначения, отказ проверки, отмену, штатную запись и сохранность RETAIN. Проверить прямую загрузку PSL и загрузку заранее проверенного LFS. Контролировать отсутствие паролей в журнале, отсутствие форматирования и повторных команд записи.
- Эта памятка не содержит исходников прошивок, адресов рабочих устройств и паролей. Настройки рабочего Finder не изменялись.
