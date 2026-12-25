using Telegram.Bot;
using Telegram.Bot.Args;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace CurlyBot.Tests.Fakes;

/// <summary>Фальшивый клиент Telegram API, записывающий все исходящие запросы.</summary>
public sealed class FakeTelegramBotClient : ITelegramBotClient
{
    private int _nextMessageId = 100;

    /// <summary>Все запросы, отправленные через клиент, в порядке отправки.</summary>
    public List<IRequest> Requests { get; } = new();

    /// <summary>Необязательный обработчик, который может бросить исключение для запроса.</summary>
    public Func<IRequest, Exception?>? ExceptionFactory { get; set; }

    /// <inheritdoc />
    public bool LocalBotServer => false;

    /// <inheritdoc />
    public long BotId => 1;

    /// <inheritdoc />
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <inheritdoc />
    public IExceptionParser ExceptionsParser { get; set; } = new DefaultExceptionParser();

    /// <inheritdoc />
    public event AsyncEventHandler<ApiRequestEventArgs>? OnMakingApiRequest;

    /// <inheritdoc />
    public event AsyncEventHandler<ApiResponseEventArgs>? OnApiResponseReceived;

    /// <summary>Возвращает последний запрос указанного типа.</summary>
    /// <typeparam name="TRequest">Тип запроса.</typeparam>
    /// <returns>Последний запрос или <see langword="null"/>.</returns>
    public TRequest? LastRequest<TRequest>() where TRequest : class, IRequest
        => Requests.OfType<TRequest>().LastOrDefault();

    /// <summary>Возвращает все запросы указанного типа.</summary>
    /// <typeparam name="TRequest">Тип запроса.</typeparam>
    /// <returns>Запросы в порядке отправки.</returns>
    public IReadOnlyList<TRequest> RequestsOfType<TRequest>() where TRequest : class, IRequest
        => Requests.OfType<TRequest>().ToArray();

    /// <inheritdoc />
    public Task<TResponse> SendRequest<TResponse>(
        IRequest<TResponse> request,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(request);

        var exception = ExceptionFactory?.Invoke(request);
        if (exception is not null)
            throw exception;

        object? result = request switch
        {
            SendMessageRequest send => CreateMessage(send.ChatId?.Identifier ?? 0, (send.Text ?? string.Empty).Length),
            SendVoiceRequest sendVoice => CreateMessage(sendVoice.ChatId?.Identifier ?? 0, 0),
            EditMessageTextRequest edit => CreateMessage(edit.ChatId?.Identifier ?? 0, 0),
            AnswerCallbackQueryRequest => true,
            DeleteMessageRequest => true,
            _ => default(TResponse)
        };

        _ = OnMakingApiRequest;
        _ = OnApiResponseReceived;
        return Task.FromResult((TResponse)result!);
    }

    /// <inheritdoc />
    public Task<bool> TestApi(CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    /// <inheritdoc />
    public Task DownloadFile(string filePath, Stream destination, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task DownloadFile(TGFile file, Stream destination, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    private Message CreateMessage(long chatId, int textLength)
    {
        _ = textLength;
        return new Message
        {
            Id = Interlocked.Increment(ref _nextMessageId),
            Chat = new Chat
            {
                Id = chatId,
                Type = ChatType.Private
            },
            Date = DateTime.UtcNow
        };
    }
}

/// <summary>HTTP-обработчик-заглушка, записывающий запросы и возвращающий заданные ответы.</summary>
public sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

    /// <summary>Запросы, прошедшие через обработчик.</summary>
    public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    /// <summary>Создаёт обработчик с функцией ответа.</summary>
    /// <param name="responder">Функция, принимающая запрос и его тело и возвращающая ответ.</param>
    public FakeHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);

        Requests.Add((request.Method, request.RequestUri?.AbsolutePath ?? string.Empty, body));
        return _responder(request, body);
    }

    /// <summary>Создаёт JSON-ответ с указанным кодом.</summary>
    /// <param name="json">Тело ответа.</param>
    /// <param name="statusCode">HTTP-статус.</param>
    /// <returns>Ответ.</returns>
    public static HttpResponseMessage Json(string json, System.Net.HttpStatusCode statusCode = System.Net.HttpStatusCode.OK)
        => new(statusCode)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
}
