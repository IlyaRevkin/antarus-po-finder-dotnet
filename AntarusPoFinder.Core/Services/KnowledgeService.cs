using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antarus.Contracts;

namespace AntarusPoFinder.Core.Services;

/// <summary>
/// База знаний глазами платформы: вики предприятия, доступная любой части Лаб, а не только
/// странице Финдера.
///
/// Статьи адресуются ПРОЗВИЩЕМ, а не путём (<see cref="ArticleId"/>). Причина та же, по которой
/// каталог не отдаёт путей: ответ службы целиком попадает в журнал обмена, а раскладка общего
/// диска предприятия в журнале никому не нужна. Прозвище считается от относительного пути внутри
/// папки знаний, поэтому одна и та же статья получает его одинаково на любой машине и в любом
/// запуске — службе не нужно ничего помнить между обменами, а она и не может: процесс живёт один
/// обмен.
///
/// Писать служба не умеет НАМЕРЕННО. Правка статьи — это правка файла на общем диске, и делается
/// она в Финдере, где человек видит, что именно он затирает (см. <see cref="KnowledgeEditor"/> и
/// его проверку отметки времени). Дать запись по строке из чужого процесса значит дать способ
/// молча переписать чужую статью.
/// </summary>
public sealed class KnowledgeService
{
    /// <summary>Сколько статей отдаём за раз, если не попросили меньше. Больше тысячи статей в
    /// вики предприятия не бывает, а ограничение сверху нужно всегда.</summary>
    private const int MaxLimit = 1000;

    /// <summary>Сколько знаков текста отдаём за одну статью. Статья — это текст для человека;
    /// файл на мегабайт означает, что туда что-то вставили по ошибке, и тянуть его в раму незачем.</summary>
    private const int MaxArticleChars = 200_000;

    private readonly Func<string?> _folder;

    public KnowledgeService(Func<string?> folder)
        => _folder = folder ?? throw new ArgumentNullException(nameof(folder));

    public Action<Exception>? OnInternalError { get; init; }

    public string Handle(string line)
    {
        if (!ServiceProtocol.TryParse(line, out var request, out var errorLine)) return errorLine;
        try
        {
            return request.Method switch
            {
                "service.hello" => ServiceProtocol.Result(request.RequestId, Hello(request.Params)),
                "knowledge.list" => ServiceProtocol.Result(request.RequestId, List(request.Params)),
                "knowledge.read" => ServiceProtocol.Result(request.RequestId, Read(request.Params)),
                "knowledge.search" => ServiceProtocol.Result(request.RequestId, Search(request.Params)),
                _ => ServiceProtocol.Error(request.RequestId, ServiceErrorCode.UnknownMethod,
                    $"Метод «{request.Method}» не поддерживается."),
            };
        }
        catch (CatalogException ex)
        {
            return ServiceProtocol.Error(request.RequestId, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            // Чужое исключение наружу не пересказываем: сообщения IO почти всегда содержат путь.
            OnInternalError?.Invoke(ex);
            return ServiceProtocol.Error(request.RequestId, ServiceErrorCode.Internal,
                $"Внутренняя ошибка базы знаний ({ex.GetType().Name}).");
        }
    }

    // ── Методы ──────────────────────────────────────────────────────────────────────────────────

    private static object Hello(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters);
        return new ServiceHello("finder.knowledge", "База знаний",
            new[] { "service.hello", "knowledge.list", "knowledge.read", "knowledge.search" });
    }

    private object List(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters, "section", "limit");
        var section = OptionalString(parameters, "section");
        var limit = OptionalInt(parameters, "limit") ?? MaxLimit;

        var articles = Articles();
        var picked = articles
            .Where(a => section is null || string.Equals(a.Section, section, StringComparison.CurrentCultureIgnoreCase))
            .ToList();

        return new
        {
            total = picked.Count,
            sections = articles.Select(a => a.Section).Distinct(StringComparer.CurrentCultureIgnoreCase)
                               .OrderBy(s => s, StringComparer.CurrentCultureIgnoreCase).ToList(),
            items = picked.Take(Math.Clamp(limit, 1, MaxLimit)).Select(Brief).ToList(),
        };
    }

    private object Read(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters, "articleId");
        var id = OptionalString(parameters, "articleId")
            ?? throw new CatalogException(ServiceErrorCode.BadRequest, "Нужен параметр articleId.");

        var folder = Folder();
        var article = Articles(folder).FirstOrDefault(a => ArticleId(folder, a.Path) == id)
            ?? throw new CatalogException(ServiceErrorCode.NotFound, "Статьи с таким articleId в базе знаний нет.");

        var text = KnowledgeBase.Read(article.Path);
        var trimmed = text.Length > MaxArticleChars;
        return new
        {
            article = Brief(folder, article),
            text = trimmed ? text[..MaxArticleChars] : text,
            truncated = trimmed,
        };
    }

    private object Search(JsonElement parameters)
    {
        ServiceProtocol.RejectUnknownParams(parameters, "query", "limit");
        var query = OptionalString(parameters, "query")
            ?? throw new CatalogException(ServiceErrorCode.BadRequest, "Нужен параметр query.");
        var limit = OptionalInt(parameters, "limit") ?? MaxLimit;

        var folder = Folder();
        var found = KnowledgeBase.Search(KnowledgeBase.List(folder), query);
        return new
        {
            total = found.Count,
            items = found.Take(Math.Clamp(limit, 1, MaxLimit)).Select(a => Brief(folder, a)).ToList(),
        };
    }

    // ── Общее ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Папка базы знаний. Её отсутствие — отказ с понятной причиной, а не пустой список:
    /// пустая вики и недоступный общий диск выглядят одинаково, а чинятся по-разному.</summary>
    private string Folder()
        => _folder() is { Length: > 0 } folder
            ? folder
            : throw new CatalogException(ServiceErrorCode.NotFound,
                "Папка базы знаний не настроена или недоступна.");

    private IReadOnlyList<KnowledgeArticle> Articles() => Articles(Folder());

    private static IReadOnlyList<KnowledgeArticle> Articles(string folder) => KnowledgeBase.List(folder);

    private object Brief(KnowledgeArticle article) => Brief(Folder(), article);

    private static object Brief(string folder, KnowledgeArticle article) => new
    {
        articleId = ArticleId(folder, article.Path),
        section = article.Section,
        title = article.Title,
        fullName = article.FullName,
    };

    /// <summary>Прозвище статьи: начало SHA-256 от относительного пути. Относительного — чтобы оно
    /// совпадало на машинах, где общий диск подключён под разными буквами, и чтобы по нему нельзя
    /// было восстановить раскладку диска.</summary>
    internal static string ArticleId(string folder, string path)
    {
        var relative = System.IO.Path.GetRelativePath(folder, path)
            .Replace(System.IO.Path.DirectorySeparatorChar, '/');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(relative.ToLowerInvariant()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static string? OptionalString(JsonElement parameters, string name) =>
        ServiceProtocol.TryString(parameters, name, out var value) ? value : null;

    private static int? OptionalInt(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            throw new CatalogException(ServiceErrorCode.BadRequest, $"Параметр {name} должен быть числом.");
        return number;
    }
}
