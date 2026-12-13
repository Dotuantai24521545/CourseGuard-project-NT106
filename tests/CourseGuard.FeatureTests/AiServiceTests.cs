using System.Net;
using System.Text;
using System.Text.Json;
using CourseGuard.Backend.Services;

internal static class AiServiceTests
{
    public static void Run()
    {
        string? originalKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
        string? originalApiUrl = Environment.GetEnvironmentVariable("COURSEGUARD_API_URL");
        Environment.SetEnvironmentVariable("OPENROUTER_API_KEY", "offline-test-key");
        Environment.SetEnvironmentVariable("COURSEGUARD_API_URL", null);
        try
        {
            TestRunner.Run("AI authentication failures do not become fabricated grades", async () =>
            {
                int calls = 0;
                using var client = new HttpClient(new SequenceHandler(_ =>
                {
                    calls++;
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                }));
                try { await NoDelay(client).GradeEssayAsync("q", "a", "a", 10m); }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && calls == 1) { return; }
                throw new InvalidOperationException($"Authentication failure must short-circuit on call 1 (calls={calls}).");
            });
            TestRunner.Run("AI malformed JSON does not become a passing essay score", async () =>
            {
                using var client = CreateClient(HttpStatusCode.OK, Envelope("invalid json"));
                try { await NoDelay(client).GradeEssayAsync("q", "a", "a", 10m); }
                catch (JsonException) { return; }
                throw new InvalidOperationException("Malformed provider content must fail.");
            });
            TestRunner.Run("AI out of range grades are rejected", async () =>
            {
                using var client = CreateClient(HttpStatusCode.OK, Envelope("{\"suggestedScore\":11,\"feedback\":\"ok\"}"));
                await MustReject(() => NoDelay(client).GradeEssayAsync("q", "a", "a", 10m));
            });
            TestRunner.Run("AI empty provider replies fail instead of masquerading as tutor answers", async () =>
            {
                using var client = CreateClient(HttpStatusCode.OK, Envelope(" "));
                await MustReject(() => NoDelay(client).AskVirtualTutorAsync("q", "a", "a"));
            });
            TestRunner.Run("AI code fenced flashcards parse correctly", async () =>
            {
                using var client = CreateClient(HttpStatusCode.OK,
                    Envelope("```json\n[{\"term\":\"TCP\",\"definition\":\"Reliable transport\"}]\n```"));
                var cards = await NoDelay(client).GenerateFlashcardsAsync("TCP", 1);
                if (cards.Count != 1 || cards[0].Term != "TCP") throw new InvalidOperationException("Flashcard parsing failed.");
            });
            TestRunner.Run("AI invalid questions cannot be imported", async () =>
            {
                using var client = CreateClient(HttpStatusCode.OK, Envelope("[{}]"));
                await MustReject(() => NoDelay(client).GenerateQuestionsAsync("TCP", 1, 0, 0));
            });
            TestRunner.Run("AI question generation accepts the requested structured set", async () =>
            {
                using var client = CreateClient(HttpStatusCode.OK, QuestionEnvelope(Question("TCP là gì?", "EASY"), Question("Khi nào cần TCP?", "MEDIUM")));
                var questions = await NoDelay(client).GenerateQuestionsAsync("TCP", 1, 1, 0);
                if (questions.Count != 2 || questions[1].Level != "MEDIUM" || questions[0].CorrectOption != "A")
                    throw new InvalidOperationException("The structured result was not preserved.");
            });
            TestRunner.Run("AI question generation rejects an incorrect difficulty count", async () =>
            {
                using var client = CreateClient(HttpStatusCode.OK, QuestionEnvelope(Question("TCP là gì?", "EASY")));
                await MustReject(() => NoDelay(client).GenerateQuestionsAsync("TCP", 0, 1, 0));
            });
            TestRunner.Run("AI question generation rejects repeated options and questions", async () =>
            {
                using var repeatedOption = CreateClient(HttpStatusCode.OK, QuestionEnvelope(Question("TCP là gì?", "EASY", "TCP")));
                await MustReject(() => NoDelay(repeatedOption).GenerateQuestionsAsync("TCP", 1, 0, 0));
                using var repeatedQuestion = CreateClient(HttpStatusCode.OK, QuestionEnvelope(Question("TCP là gì?", "EASY"), Question("TCP là gì?", "EASY")));
                await MustReject(() => NoDelay(repeatedQuestion).GenerateQuestionsAsync("TCP", 2, 0, 0));
            });
            TestRunner.Run("AI question generation falls back across 502 and 429 upstream errors", async () =>
            {
                int calls = 0;
                using var client = new HttpClient(new SequenceHandler(_ =>
                {
                    calls++;
                    if (calls == 1)
                        return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{\"error\":{\"message\":\"Bad gateway\"}}", Encoding.UTF8, "application/json") };
                    if (calls == 2)
                        return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":{\"message\":\"Rate limit\"}}", Encoding.UTF8, "application/json") };
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(QuestionEnvelope(Question("HTTP là gì?", "EASY")), Encoding.UTF8, "application/json") };
                }));
                var questions = await NoDelay(client).GenerateQuestionsAsync("HTTP", 1, 0, 0);
                if (calls != 3 || questions.Count != 1 || questions[0].Content != "HTTP là gì?")
                    throw new InvalidOperationException($"Fallback did not succeed as expected (calls={calls}, count={questions.Count}).");
            });
            TestRunner.Run("AI falls back across empty reply, 503, and 400 and preserves tutor prose", async () =>
            {
                int qCalls = 0;
                using var qClient = new HttpClient(new SequenceHandler(_ =>
                {
                    qCalls++;
                    if (qCalls == 1)
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Envelope(" "), Encoding.UTF8, "application/json") };
                    if (qCalls == 2)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                    if (qCalls == 3)
                        return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"Unsupported parameter\"}", Encoding.UTF8, "application/json") };
                    string proseWrapped = "Danh sách [1]:\n```json\n" + JsonSerializer.Serialize(new { questions = new[] { Question("TLS là gì?", "EASY") } }) + "\n```";
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Envelope(proseWrapped), Encoding.UTF8, "application/json") };
                }));
                var questions = await NoDelay(qClient).GenerateQuestionsAsync("TLS", 1, 0, 0);
                if (qCalls != 4 || questions.Count != 1 || questions[0].Content != "TLS là gì?")
                    throw new InvalidOperationException($"Empty/503/400 fallback failed (calls={qCalls}).");

                using var tutorClient = CreateClient(HttpStatusCode.OK, Envelope("Ví dụ [1]: dùng khối { return x; } trong C#."));
                string tutorAnswer = await NoDelay(tutorClient).AskVirtualTutorAsync("C#", "Basics", "How?");
                if (!tutorAnswer.StartsWith("Ví dụ [1]:", StringComparison.Ordinal))
                    throw new InvalidOperationException($"Tutor prose was unexpectedly truncated: {tutorAnswer}");
            });
            TestRunner.Run("AI exhausted 502 fallback propagates BadGateway after trying all models", async () =>
            {
                int calls = 0;
                using var client = new HttpClient(new SequenceHandler(_ =>
                {
                    calls++;
                    return new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                }));
                try { await NoDelay(client).GenerateQuestionsAsync("TCP", 1, 0, 0); }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadGateway && calls >= 5) { return; }
                throw new InvalidOperationException($"Expected exhausted BadGateway after trying all candidates (calls={calls}).");
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENROUTER_API_KEY", originalKey);
            Environment.SetEnvironmentVariable("COURSEGUARD_API_URL", originalApiUrl);
        }
    }

    private static AiQuestionGeneratorService NoDelay(HttpClient client) => new(client, (_, _) => Task.CompletedTask);

    private static async Task MustReject(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("Invalid response was accepted.");
    }

    private static string Envelope(string content) =>
        JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });

    private static string QuestionEnvelope(params AiGeneratedQuestion[] questions) =>
        Envelope(JsonSerializer.Serialize(new { questions }));

    private static AiGeneratedQuestion Question(string text, string level, string optionB = "UDP") => new()
    {
        Content = text, Level = level, OptionA = "TCP", OptionB = optionB, OptionC = "ARP", OptionD = "ICMP",
        CorrectOption = "A", Explanation = "TCP cung cấp cơ chế truyền tin cậy theo thứ tự."
    };

    private static HttpClient CreateClient(HttpStatusCode status, string body) => new(new ResponseHandler(status, body));

    private sealed class ResponseHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class SequenceHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
