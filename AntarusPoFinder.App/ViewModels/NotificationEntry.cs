using AntarusPoFinder.Core.Domain;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AntarusPoFinder.App.ViewModels;

/// <summary>Одна строка в окне истории уведомлений — надстройка над <see cref="StoredNotification"/>
/// (то, что лежит в базе) с тем, что в базу не кладётся: действием «Показать».
///
/// Сюда попадает каждый вызов ShowStatus() и каждое появление баннера (обновление приложения,
/// обновление прошивок, синхронизация конфига), так что сообщение, мигнувшее в строке состояния на
/// четыре секунды, потом всё равно можно найти.
///
/// ⚠️ Это НЕ record, хотя им было. Признак «прочитано» и счётчик повторов теперь меняются у живого
/// объекта и обязаны доходить до уже нарисованной строки списка: у record'а «пометить прочитанным»
/// означало замену элемента коллекции целиком, из-за чего ListBox пересоздавал контейнер строки —
/// а именно контейнер и сообщает, что строку показали. Получалась петля «показали → заменили →
/// показали».</summary>
public class NotificationEntry : ObservableObject
{
    public NotificationEntry(StoredNotification stored, Action? reopen = null, bool reopenIsModal = false)
    {
        Id = stored.Id;
        Text = stored.Text;
        Category = stored.Category;
        ActionTag = stored.ActionTag;
        _when = stored.When;
        _repeats = stored.Repeats;
        _isRead = stored.IsRead;
        _isNew = !stored.IsRead;
        _reopen = reopen;
        ReopenIsModal = reopenIsModal;
    }

    /// <summary>id строки в таблице notifications — по нему уведомление помечается прочитанным и
    /// удаляется поштучно.</summary>
    public long Id { get; }

    public string Text { get; }

    public NotificationCategory Category { get; }

    public string? ActionTag { get; internal set; }

    private Action? _reopen;

    /// <summary>Действие «Показать»: вернуть тот самый баннер («Обновить сейчас») или открыть окно
    /// подробностей, вместо того чтобы просто пересказать текст.
    ///
    /// В базе хранится только ActionTag. После загрузки истории NotificationCenter восстанавливает
    /// делегат через резолвер; если метка неизвестна или данные недоступны, кнопки нет.</summary>
    public Action? Reopen
    {
        get => _reopen;
        set
        {
            if (SetProperty(ref _reopen, value)) OnPropertyChanged(nameof(CanReopen));
        }
    }

    /// <summary>Reopen открывает МОДАЛЬНОЕ окно подробностей поверх (напр. «Что нового»), а не
    /// баннер-призыв на главном окне. Тогда окно истории уведомлений закрывать НЕ надо: подробности
    /// показываются сверху, и после их закрытия оператор остаётся в списке уведомлений и может
    /// открыть следующее (жалоба «после «Закрыть» в подробностях схлопывается всё окно уведомлений —
    /// приходится открывать заново, чтобы прочитать остальные»). Для баннер-reopen (UpdateBannerVisible
    /// и т.п.) флаг остаётся false: баннер рисуется на главном окне, за модальным окном истории его не
    /// видно, поэтому его как раз надо закрыть — прежнее поведение.</summary>
    public bool ReopenIsModal { get; set; }

    private DateTime _when;

    /// <summary>Время последнего появления. У повтора обновляется — запись поднимается наверх.</summary>
    public DateTime When
    {
        get => _when;
        set
        {
            if (SetProperty(ref _when, value)) OnPropertyChanged(nameof(WhenLabel));
        }
    }

    /// <summary>Дата в подписи появилась вместе с сохранением истории: пока она жила в памяти одного
    /// запуска, «11:36:50» однозначно означало «сегодня». Теперь в списке лежат и позавчерашние
    /// записи, и одно время суток без даты вводит в заблуждение. Сегодняшние остаются короткими —
    /// иначе узкая колонка слева заполнится датами, одинаковыми у всего списка.</summary>
    public string WhenLabel => When.Date == DateTime.Today
        ? When.ToString("HH:mm:ss")
        : When.ToString("dd.MM HH:mm");

    public bool CanReopen => Reopen is not null;

    public string CategoryLabel => NotificationCategoryInfo.Label(Category);

    private int _repeats;

    /// <summary>Сколько раз пришло ровно это же сообщение. Повторы не заводят новую строку, а
    /// поднимают эту наверх и увеличивают счётчик — иначе одна залипшая фоновая ошибка (падающий на
    /// каждом тике приём конфига) за рабочий день превращала историю в несколько сотен одинаковых
    /// строк, среди которых уже не найти ничего другого. Ровно эта жалоба и была: «за рабочий день
    /// под 500 уведомлений».</summary>
    public int Repeats
    {
        get => _repeats;
        set
        {
            if (SetProperty(ref _repeats, value)) OnPropertyChanged(nameof(DisplayText));
        }
    }

    /// <summary>Текст для списка: у повторов — со счётчиком, чтобы «случилось один раз» и
    /// «повторяется каждую минуту» различались с одного взгляда.</summary>
    public string DisplayText => Repeats > 1 ? $"{Text}  ×{Repeats}" : Text;

    private bool _isRead;

    /// <summary>Оператор уже видел это уведомление в окне истории.
    ///
    /// ⚠️ Прочитанные БОЛЬШЕ НЕ ПРЯЧУТСЯ. Раньше окно при закрытии метило прочитанным ВЕСЬ список, а
    /// список по умолчанию показывал только непрочитанное, — и второе открытие колокольчика давало
    /// пустое окно. Это и есть жалоба «практически всегда уведомления остаются пустыми»
    /// (воспроизведено живым прогоном scratchpad/live/notifications_run.py: при первом открытии две
    /// записи, при втором — ноль). Теперь признак решает ровно одно: считать ли уведомление в
    /// счётчике на колокольчике. Убирает записи из списка только человек — кнопкой удаления.
    ///
    /// Повтор снимает признак (см. Database.SaveNotification): ошибка, случившаяся снова, — это
    /// новая информация.</summary>
    public bool IsRead
    {
        get => _isRead;
        set => SetProperty(ref _isRead, value);
    }

    private bool _isNew;

    /// <summary>Пометка «это было новым, когда вы открыли окно» — точка акцентным цветом и
    /// полужирный текст в списке.
    ///
    /// ⚠️ Почему отдельно от <see cref="IsRead"/>, а не по нему. «Прочитано» ставится в тот же миг,
    /// когда строку нарисовали, — иначе счётчик гас бы не по прочтении. Если бы по нему же рисовалась
    /// и пометка, она пропадала бы за один кадр: человек открыл окно и не увидел вообще ничего, что
    /// отличало бы новое от вчерашнего. Поэтому пометка снимается не показом, а только следующим
    /// открытием окна (NotificationHistoryWindow ставит её заново по IsRead) или кнопкой «Всё
    /// прочитано». Повтор возвращает её: случилось снова — снова новость.</summary>
    public bool IsNew
    {
        get => _isNew;
        set => SetProperty(ref _isNew, value);
    }
}
