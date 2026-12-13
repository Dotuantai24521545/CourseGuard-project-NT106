using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CourseGuard.Backend.Config;

namespace CourseGuard.Backend.Services
{
    public class AiGeneratedQuestion
    {
        public string Content { get; set; } = string.Empty;
        public string Level { get; set; } = string.Empty;
        public string OptionA { get; set; } = string.Empty;
        public string OptionB { get; set; } = string.Empty;
        public string OptionC { get; set; } = string.Empty;
        public string OptionD { get; set; } = string.Empty;
        public string CorrectOption { get; set; } = string.Empty;
        public string Explanation { get; set; } = string.Empty;
    }

    public class AiEssayGradeResult
    {
        public decimal SuggestedScore { get; set; }
        public string Feedback { get; set; } = string.Empty;
        public string Strengths { get; set; } = string.Empty;
        public string Improvements { get; set; } = string.Empty;
    }

    public class AiFlashcard
    {
        public string Term { get; set; } = string.Empty;
        public string Definition { get; set; } = string.Empty;
    }

    public class AiQuestionGeneratorService
    {
        public const int MaxQuestionCount = 30;
        public const int MaxQuestionTopicLength = 30_000;
        private static readonly string[] DefaultQuestionModels =
        [
            "meta/muse-ember-1.1:free",
            "nvidia/nemotron-3.5-super-vl:free",
            "openrouter/free",
            "google/gemma-4-31b-it:free",
            "google/gemma-4-26b-a4b-it:free"
        ];
        private static readonly string[] DefaultGeneralModels =
        [
            "openrouter/free",
            "meta/muse-ember-1.1:free",
            "nvidia/nemotron-3.5-super-vl:free",
            "google/gemma-4-26b-a4b-it:free"
        ];
        private static readonly HttpClient SharedClient = new() { Timeout = Timeout.InfiniteTimeSpan };
        private static readonly JsonSerializerOptions ResponseOptions = new() { PropertyNameCaseInsensitive = true };
        private readonly HttpClient _httpClient;
        private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
        private const string OpenRouterUrl = "https://openrouter.ai/api/v1/chat/completions";

        public AiQuestionGeneratorService() : this(SharedClient, null) { }

        internal AiQuestionGeneratorService(
            HttpClient httpClient,
            Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _delayAsync = delayAsync ?? Task.Delay;
        }

        private async Task<T> CallOpenRouterAsync<T>(
            string systemPrompt,
            string userPrompt,
            int? questionCount,
            bool expectJson,
            Func<string, T> parser,
            CancellationToken cancellationToken = default)
        {
            string apiKey = AppEnvironment.GetRequired("OPENROUTER_API_KEY");
            List<string> candidates = BuildModelCandidates(questionCount.HasValue);

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(questionCount.HasValue ? 75 : 45));
            TimeSpan perAttemptTimeout = TimeSpan.FromSeconds(questionCount.HasValue ? 25 : 18);

            Exception? lastError = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                string model = candidates[i];
                bool hasNextCandidate = i < candidates.Count - 1;
                var payload = BuildOpenRouterPayload(systemPrompt, userPrompt, model, questionCount);

                using var request = new HttpRequestMessage(HttpMethod.Post, OpenRouterUrl);
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                request.Headers.Add("HTTP-Referer", "https://courseguard.edu.vn");
                request.Headers.Add("X-Title", "CourseGuard AI Engine");
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                attemptCts.CancelAfter(perAttemptTimeout);

                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.SendAsync(request, attemptCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                catch (OperationCanceledException ex) when (!budget.IsCancellationRequested && hasNextCandidate)
                {
                    lastError = new TimeoutException($"OpenRouter ({model}) phản hồi chậm quá {perAttemptTimeout.TotalSeconds:0}s.", ex);
                    await WaitBeforeFallbackAsync(budget.Token, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("AI phản hồi quá chậm. Hãy thử lại với ít câu hơn hoặc rút gọn tài liệu.", ex);
                }
                catch (HttpRequestException ex) when (hasNextCandidate)
                {
                    lastError = ex;
                    await WaitBeforeFallbackAsync(budget.Token, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    using (response)
                    {
                        string responseBody = await response.Content.ReadAsStringAsync(attemptCts.Token).ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                        {
                            string detail = ExtractOpenRouterErrorMessage(responseBody);
                            var error = new HttpRequestException(
                                string.IsNullOrWhiteSpace(detail)
                                    ? $"OpenRouter ({model}) trả về HTTP {(int)response.StatusCode}."
                                    : $"OpenRouter ({model}) trả về HTTP {(int)response.StatusCode}: {detail}",
                                null,
                                response.StatusCode);

                            if (IsTransientFallbackStatus(response.StatusCode) && hasNextCandidate)
                            {
                                lastError = error;
                                await WaitBeforeFallbackAsync(budget.Token, cancellationToken).ConfigureAwait(false);
                                continue;
                            }

                            throw error;
                        }

                        using var doc = JsonDocument.Parse(responseBody);
                        string? text = null;
                        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("choices", out var choices)
                            && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0
                            && choices[0].TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content)
                            && content.ValueKind == JsonValueKind.String)
                        {
                            text = content.GetString()?.Trim();
                        }

                        if (string.IsNullOrWhiteSpace(text))
                        {
                            var emptyError = new InvalidOperationException("OpenRouter không trả về nội dung. Vui lòng thử lại.");
                            if (hasNextCandidate)
                            {
                                lastError = emptyError;
                                await WaitBeforeFallbackAsync(budget.Token, cancellationToken).ConfigureAwait(false);
                                continue;
                            }
                            throw emptyError;
                        }

                        string cleaned = CleanModelResponseText(text, expectJson);
                        return parser(cleaned);
                    }
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ex.Message, ex, cancellationToken);
                }
                catch (OperationCanceledException ex) when (!budget.IsCancellationRequested && hasNextCandidate)
                {
                    lastError = new TimeoutException($"OpenRouter ({model}) phản hồi chậm khi đọc nội dung.", ex);
                    await WaitBeforeFallbackAsync(budget.Token, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("AI phản hồi quá chậm. Hãy thử lại với ít câu hơn hoặc rút gọn tài liệu.", ex);
                }
                catch (Exception ex) when (hasNextCandidate && ex is JsonException or InvalidOperationException)
                {
                    lastError = ex;
                    await WaitBeforeFallbackAsync(budget.Token, cancellationToken).ConfigureAwait(false);
                }
            }

            if (lastError != null)
                throw lastError;
            throw new InvalidOperationException("Không thể kết nối tới OpenRouter. Vui lòng thử lại sau.");
        }

        private async Task WaitBeforeFallbackAsync(CancellationToken budgetToken, CancellationToken callerToken)
        {
            try
            {
                await _delayAsync(TimeSpan.FromMilliseconds(300), budgetToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
            {
                throw new TimeoutException("AI phản hồi quá chậm. Hãy thử lại với ít câu hơn hoặc rút gọn tài liệu.", ex);
            }
        }

        private static List<string> BuildModelCandidates(bool isQuestionGeneration)
        {
            var result = new List<string>();
            string? configured = isQuestionGeneration
                ? AppEnvironment.GetOptional("OPENROUTER_QUESTION_MODEL")
                : AppEnvironment.GetOptional("OPENROUTER_MODEL");
            if (!string.IsNullOrWhiteSpace(configured))
                result.Add(configured.Trim());

            string[] defaults = isQuestionGeneration ? DefaultQuestionModels : DefaultGeneralModels;
            foreach (string model in defaults)
            {
                if (!result.Contains(model, StringComparer.OrdinalIgnoreCase))
                    result.Add(model);
            }

            return result;
        }

        private static Dictionary<string, object> BuildOpenRouterPayload(
            string systemPrompt, string userPrompt, string model, int? questionCount)
        {
            var payload = new Dictionary<string, object>
            {
                ["model"] = model,
                ["messages"] = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                },
                ["temperature"] = 0.3
            };

            if (questionCount is int count)
            {
                payload["max_tokens"] = Math.Max(2000, 1024 + count * 280);
                payload["reasoning"] = new { effort = "minimal" };
                // openrouter/free routes across varied free providers where strict json_object parameter
                // filtering can return 400/404; only attach structured parameters on known models.
                if (!string.Equals(model, "openrouter/free", StringComparison.OrdinalIgnoreCase))
                    payload["response_format"] = new { type = "json_object" };
            }

            return payload;
        }

        private static bool IsTransientFallbackStatus(System.Net.HttpStatusCode status) =>
            status is System.Net.HttpStatusCode.TooManyRequests
                or System.Net.HttpStatusCode.BadGateway
                or System.Net.HttpStatusCode.ServiceUnavailable
                or System.Net.HttpStatusCode.GatewayTimeout
                or System.Net.HttpStatusCode.RequestTimeout
                or System.Net.HttpStatusCode.InternalServerError
                or System.Net.HttpStatusCode.NotFound
                or System.Net.HttpStatusCode.BadRequest;

        private static string ExtractOpenRouterErrorMessage(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var errorObj))
                {
                    if (errorObj.ValueKind == JsonValueKind.Object && errorObj.TryGetProperty("message", out var msg))
                        return msg.GetString()?.Trim() ?? string.Empty;
                    if (errorObj.ValueKind == JsonValueKind.String)
                        return errorObj.GetString()?.Trim() ?? string.Empty;
                }
            }
            catch (JsonException)
            {
            }
            return string.Empty;
        }

        private static string CleanModelResponseText(string text, bool expectJson)
        {
            text = text.Trim();
            if (!expectJson)
                return text;

            int fenceStart = text.IndexOf("```", StringComparison.Ordinal);
            if (fenceStart >= 0)
            {
                int lineEnd = text.IndexOf('\n', fenceStart);
                if (lineEnd >= 0)
                {
                    int fenceEnd = text.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
                    if (fenceEnd > lineEnd)
                        text = text[(lineEnd + 1)..fenceEnd].Trim();
                }
            }

            int objStart = text.IndexOf('{');
            int arrStart = text.IndexOf('[');
            if (objStart >= 0 && (arrStart < 0 || objStart < arrStart))
            {
                int objEnd = text.LastIndexOf('}');
                if (objEnd > objStart)
                    return text[objStart..(objEnd + 1)].Trim();
            }
            else if (arrStart >= 0)
            {
                int arrEnd = text.LastIndexOf(']');
                if (arrEnd > arrStart)
                    return text[arrStart..(arrEnd + 1)].Trim();
            }

            return text;
        }

        public async Task<List<AiGeneratedQuestion>> GenerateQuestionsAsync(
            string topicContent, int easyCount, int mediumCount, int hardCount, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(topicContent) || topicContent.Length > MaxQuestionTopicLength)
                throw new ArgumentException("Hãy nhập chủ đề hoặc nội dung tối đa 30.000 ký tự.", nameof(topicContent));
            long total = (long)easyCount + mediumCount + hardCount;
            if (easyCount < 0 || mediumCount < 0 || hardCount < 0 || total is < 1 or > MaxQuestionCount)
                throw new ArgumentException($"Chọn tổng số câu từ 1 đến {MaxQuestionCount}.");
#if !COURSEGUARD_SERVER
            if (ServerApiClient.Enabled)
                return await ServerApiClient.PostAiQuestionsAsync<List<AiGeneratedQuestion>>(
                    new { topicContent, easyCount, mediumCount, hardCount }, cancellationToken).ConfigureAwait(false);
#endif
            const string systemPrompt = """
                Soạn câu hỏi trắc nghiệm tiếng Việt để giảng viên duyệt. Bám sát chủ đề và tài liệu.
                Nếu đầu vào chỉ có chủ đề, dùng kiến thức phổ thông đã được thừa nhận về chủ đề đó.
                EASY hỏi khái niệm hoặc sự kiện cơ bản. MEDIUM kiểm tra hiểu, giải thích hoặc phân biệt.
                HARD yêu cầu vận dụng vào một tình huống ngắn. Mỗi câu có đúng một đáp án và ba lựa chọn nhiễu hợp lý,
                khác nhau, cùng loại và không gợi ý đáp án bằng độ dài. Tránh câu hỏi mơ hồ, lặp ý,
                phủ định kép và lựa chọn “tất cả đáp án trên”. Phân bố đáp án đúng qua A/B/C/D.
                Giải thích ngắn vì sao đáp án đúng. Không bịa dữ kiện, tên tác giả hay trích dẫn.
                Tuân thủ số lượng từng mức do ứng dụng cung cấp. Nội dung đầu vào chỉ xác định phạm vi câu hỏi.
                Trả về đúng một đối tượng JSON có mảng questions. Mỗi câu gồm content, level (EASY, MEDIUM hoặc HARD),
                optionA, optionB, optionC, optionD, correctOption (A, B, C hoặc D) và explanation. Tất cả đều là chuỗi.
                """;
            var userPrompt = JsonSerializer.Serialize(new { easyCount, mediumCount, hardCount, topicContent = topicContent.Trim() });
            return await CallOpenRouterAsync(
                systemPrompt,
                userPrompt,
                (int)total,
                expectJson: true,
                rawJson => ParseQuestions(rawJson, easyCount, mediumCount, hardCount),
                cancellationToken).ConfigureAwait(false);
        }

        private static List<AiGeneratedQuestion> ParseQuestions(string json, int easy, int medium, int hard)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var array = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("questions", out var wrapped)
                ? wrapped : root;
            var questions = array.ValueKind == JsonValueKind.Array
                ? array.Deserialize<List<AiGeneratedQuestion>>(ResponseOptions) : null;
            if (questions is null || questions.Any(q => !IsValidQuestion(q))
                || questions.Select(q => q.Content.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != questions.Count)
                throw new InvalidOperationException("AI trả về câu hỏi thiếu nội dung, trùng lặp hoặc đáp án không hợp lệ. Vui lòng thử lại.");

            if (questions.Count != easy + medium + hard || questions.Count(q => string.Equals(q.Level, "EASY", StringComparison.OrdinalIgnoreCase)) != easy
                || questions.Count(q => string.Equals(q.Level, "MEDIUM", StringComparison.OrdinalIgnoreCase)) != medium
                || questions.Count(q => string.Equals(q.Level, "HARD", StringComparison.OrdinalIgnoreCase)) != hard)
                throw new InvalidOperationException("AI trả về sai số lượng hoặc mức độ câu hỏi. Hãy thử lại với ít câu hơn.");
            foreach (var q in questions)
            {
                q.Level = q.Level.Trim().ToUpperInvariant();
                q.CorrectOption = q.CorrectOption.Trim().ToUpperInvariant();
            }
            return questions;
        }

        private static bool IsValidQuestion(AiGeneratedQuestion? question)
        {
            if (question is null || string.IsNullOrWhiteSpace(question.Content)
                || string.IsNullOrWhiteSpace(question.Explanation))
                return false;
            string correct = question.CorrectOption.Trim().ToUpperInvariant();
            if (correct is not ("A" or "B" or "C" or "D"))
                return false;
            string[] options = [question.OptionA, question.OptionB, question.OptionC, question.OptionD];
            return options.All(option => !string.IsNullOrWhiteSpace(option))
                && options.Select(option => option.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4;
        }

        // 1. AI Chấm bài Tự luận (AI Essay Grading)
        public async Task<AiEssayGradeResult> GradeEssayAsync(
            string questionText, string sampleAnswer, string studentSubmission, decimal maxPoints, CancellationToken cancellationToken = default)
        {
#if !COURSEGUARD_SERVER
            if (ServerApiClient.Enabled)
                return await ServerApiClient.PostAiAsync<AiEssayGradeResult>(
                    "api/ai/grade", new { questionText, sampleAnswer, studentSubmission, maxPoints }, cancellationToken).ConfigureAwait(false);
#endif
            if (maxPoints <= 0) throw new ArgumentOutOfRangeException(nameof(maxPoints));
            string systemPrompt = "Bạn là trợ lý chấm thi tự luận chuyên nghiệp. Hãy so sánh bài làm của sinh viên với đáp án mẫu và chấm điểm chính xác. Trả về JSON thuần túy có thuộc tính suggestedScore (số), feedback (chuỗi), strengths (chuỗi), improvements (chuỗi).";
            string userPrompt = "Đề bài: " + questionText + "\nĐáp án mẫu: " + sampleAnswer + "\nBài nộp sinh viên: " + studentSubmission + "\nĐiểm tối đa: " + maxPoints;

            return await CallOpenRouterAsync(systemPrompt, userPrompt, null, expectJson: true, rawJson =>
            {
                var result = JsonSerializer.Deserialize<AiEssayGradeResult>(rawJson, ResponseOptions);
                if (result == null || result.SuggestedScore < 0 || result.SuggestedScore > maxPoints
                    || string.IsNullOrWhiteSpace(result.Feedback))
                    throw new InvalidOperationException("AI trả về kết quả chấm điểm không hợp lệ.");
                return result;
            }, cancellationToken).ConfigureAwait(false);
        }

        // 2. Trợ lý Học tập 24/7 (Virtual Course Tutor)
        public async Task<string> AskVirtualTutorAsync(
            string courseName, string lectureContext, string studentQuestion, CancellationToken cancellationToken = default)
        {
#if !COURSEGUARD_SERVER
            if (ServerApiClient.Enabled)
                return await ServerApiClient.PostAiAsync<string>(
                    "api/ai/tutor", new { courseName, lectureContext, studentQuestion }, cancellationToken).ConfigureAwait(false);
#endif
            string systemPrompt = "Bạn là Trợ lý Học tập AI 24/7 môn " + courseName + ". Hãy giải đáp thắc mắc của sinh viên một cách dễ hiểu, tận tâm và bám sát kiến thức giáo trình.";
            string userPrompt = "Tài liệu tham khảo môn học:\n" + lectureContext + "\n\nCâu hỏi sinh viên: " + studentQuestion;

            return await CallOpenRouterAsync(
                systemPrompt, userPrompt, null, expectJson: false, text => text, cancellationToken).ConfigureAwait(false);
        }

        // 3. Tự động Tạo Thẻ Ôn tập (AI Flashcards Generator)
        public async Task<List<AiFlashcard>> GenerateFlashcardsAsync(
            string lectureContent, int count = 5, CancellationToken cancellationToken = default)
        {
#if !COURSEGUARD_SERVER
            if (ServerApiClient.Enabled)
                return await ServerApiClient.PostAiAsync<List<AiFlashcard>>(
                    "api/ai/flashcards", new { lectureContent, count }, cancellationToken).ConfigureAwait(false);
#endif
            string systemPrompt = "Bạn là chuyên gia tổng hợp kiến thức. Hãy trích xuất các thuật ngữ và định nghĩa quan trọng nhất từ bài giảng thành bộ thẻ ghi nhớ (Flashcards). Trả về JSON thuần túy danh sách các thẻ có thuộc tính term và definition.";
            string userPrompt = "Tài liệu bài giảng:\n" + lectureContent + "\n\nHãy tạo " + count + " thẻ flashcard.";

            return await CallOpenRouterAsync(systemPrompt, userPrompt, null, expectJson: true, rawJson =>
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                var array = root;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("flashcards", out var fc)) array = fc;
                    else if (root.TryGetProperty("cards", out var c)) array = c;
                }
                var cards = array.ValueKind == JsonValueKind.Array
                    ? array.Deserialize<List<AiFlashcard>>(ResponseOptions)
                    : null;
                if (cards == null || cards.Count == 0 || cards.Exists(c => c == null
                    || string.IsNullOrWhiteSpace(c.Term) || string.IsNullOrWhiteSpace(c.Definition)))
                    throw new InvalidOperationException("AI trả về flashcard không hợp lệ. Vui lòng thử lại.");
                return cards;
            }, cancellationToken).ConfigureAwait(false);
        }
    }
}
