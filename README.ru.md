<p align="center"><img src="images/logo.png" width="96" alt="Логотип Uninstaller"></p>

<h1 align="center">Uninstaller</h1>

<p align="center">
  <b>Удаляет программу вместе с её остатками и позволяет всё вернуть.</b><br>
  Современный деинсталлятор для Windows 10 и 11.
</p>

<p align="center">
  <a href="https://github.com/Nikitabezruchko/Uninstaller-releases/releases/latest"><img src="https://img.shields.io/github/v/release/Nikitabezruchko/Uninstaller-releases?label=%D0%B2%D0%B5%D1%80%D1%81%D0%B8%D1%8F&color=5566c3" alt="версия"></a>
  <a href="https://github.com/Nikitabezruchko/Uninstaller-releases/releases"><img src="https://img.shields.io/github/downloads/Nikitabezruchko/Uninstaller-releases/total?label=%D0%B7%D0%B0%D0%B3%D1%80%D1%83%D0%B7%D0%BA%D0%B8&color=5566c3" alt="загрузки"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011%20(x64)-5566c3" alt="Windows 10 | 11 (x64)">
</p>

<p align="center">
  <a href="https://github.com/Nikitabezruchko/Uninstaller-releases/releases/latest"><b>Скачать</b></a> ·
  <a href="#как-это-работает">Как это работает</a> ·
  <a href="#возможности">Возможности</a> ·
  <a href="#вопросы-и-ответы">Вопросы и ответы</a> ·
  <a href="README.md">English</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/main-dark.png">
    <img src="images/main-light.png" width="900" alt="Список программ: категории, поиск и сведения о программе">
  </picture>
</p>

## Зачем нужен Uninstaller

Штатный деинсталлятор часто оставляет папки в AppData, ключи реестра, службы и записи автозагрузки. Uninstaller находит их, объясняет каждую находку и удаляет только то, что вы выбрали.

| | |
|---|---|
| **Безопасно** | То, что может принадлежать другой программе, нельзя отметить, и по умолчанию оно даже не показывается. Защищённые папки и ключи Windows не затрагиваются. |
| **Понятно** | У каждой находки написано, почему она связана с программой и насколько это надёжно. |
| **Обратимо** | По умолчанию остатки попадают в карантин. Вернуть можно всё сразу или по одному. |
| **Приятно** | Спокойный интерфейс, светлая и тёмная темы, шесть языков. |

## Как это работает

**1. Выберите программу и нажмите «Удалить».** Сначала запустится её собственный деинсталлятор. Если его нет, Uninstaller сам найдёт файлы и записи программы.

**2. Просмотрите, что осталось.** Файлы и папки, реестр, службы, задачи планировщика, автозагрузка, ярлыки, ассоциации файлов и правила брандмауэра.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/leftovers-dark.png">
    <img src="images/leftovers-light.png" width="900" alt="Найденные остатки с причиной и уровнем уверенности">
  </picture>
</p>

**3. Удалите отмеченное.** По умолчанию оно хранится в карантине 30 дней, до 10 ГБ.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/quarantine-dark.png">
    <img src="images/quarantine-light.png" width="900" alt="Карантин: что удалено и как это вернуть">
  </picture>
</p>

## Возможности

- **Все программы в одном списке:** обычные программы, MSI, приложения Microsoft Store, пакеты Scoop и Chocolatey.
- **Несколько программ за раз** с одним общим списком остатков в конце.
- **Игры** Steam, Epic Games, GOG, Ubisoft Connect, EA app, Riot и Battle.net. Сохранения показываются отдельно и по умолчанию не отмечены.
- **Битые записи:** программы уже нет, а в списке Windows она осталась.
- **Потерянные программы:** папки программ, о которых Windows уже не знает. Заранее ничего не отмечено.
- **Компоненты Windows,** которые вам не нужны, можно выключить и включить обратно.
- **Пункт в контекстном меню Проводника** (по умолчанию выключен).
- **Языки:** русский, английский, немецкий, испанский, французский и украинский.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/extras-dark.png">
    <img src="images/extras-light.png" width="900" alt="Дополнительно: программы без записи в Windows и компоненты Windows">
  </picture>
</p>

## Установка

1. Откройте [последний выпуск](https://github.com/Nikitabezruchko/Uninstaller-releases/releases/latest).
2. В разделе **Assets** скачайте `Uninstaller-setup-*.exe` и запустите.

**Требования:** Windows 10 или 11 (x64) и права администратора. Отдельно ставить .NET не нужно.

## Вопросы и ответы

<details>
<summary><b>Почему Windows показывает предупреждение SmartScreen?</b></summary>
<br>
У установщика пока нет цифровой подписи издателя. Скачивайте его только с этой страницы.
</details>

<details>
<summary><b>Можно ли вернуть удалённое?</b></summary>
<br>
Да, пока оно в карантине. Откройте <b>Карантин</b>, выберите программу и нажмите <b>Восстановить</b>. Так возвращаются остатки, но не сама программа, которую удалил её деинсталлятор. Если вы выключили карантин или выбрали удаление навсегда, вернуть удалённое нельзя.
</details>

<details>
<summary><b>Выходит ли программа в интернет?</b></summary>
<br>
Раз в сутки она проверяет новую версию. Проверку можно выключить в настройках.
</details>

<details>
<summary><b>Доступен ли исходный код?</b></summary>
<br>
Да, он в этом репозитории. См. <a href="#сборка-из-исходного-кода">Сборка из исходного кода</a>.
</details>

## Сборка из исходного кода

Нужны Windows и .NET 10 SDK; точная версия указана в [global.json](global.json).

```powershell
dotnet build
dotnet test
powershell -ExecutionPolicy Bypass -File installer/build.ps1   # установщик, в artifacts/installer
```

| Проект | Что делает |
|---|---|
| `src/Uninstaller.Core` | Поиск остатков, правила безопасности и сценарии удаления. К системе напрямую не обращается. |
| `src/Uninstaller.Platform` | Реестр, файлы, службы, MSI, приложения Store, планировщик задач и брандмауэр. |
| `src/Uninstaller.App` | Интерфейс: WPF, WPF-UI и CommunityToolkit.Mvvm. |

Тесты работают на подделках или в собственной временной папке и не удаляют ваши программы. Собранная вами версия не проверяет обновления. Пометки вроде `F-093`, `S-05` или `ADR-014` в комментариях ссылаются на внутренние заметки, которых в репозитории нет.

## Обратная связь

Нашли ошибку или чего-то не хватает? [Напишите об этом](https://github.com/Nikitabezruchko/Uninstaller-releases/issues/new/choose), можно по-русски.

## Лицензия

[GPL-3.0](LICENSE). Сторонние компоненты перечислены в [THIRD-PARTY-NOTICES.txt](src/Uninstaller.App/THIRD-PARTY-NOTICES.txt).

<sub>Интерфейс на скриншотах английский, данные демонстрационные. Названия программ принадлежат их владельцам.</sub>
