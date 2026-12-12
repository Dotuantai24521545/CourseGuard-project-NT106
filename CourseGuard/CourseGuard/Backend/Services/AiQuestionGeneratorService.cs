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
        private const string DefaultQuestionModel = "google/gemma-4-31b-it:free";
        private const string FallbackQuestionModel = "google/gemma-4-26b-a4b-it:free";
        private static readonly HttpClient SharedClient = new() { Timeout = Timeout.InfiniteTimeSpan };
        private static readonly JsonSerializerOptions ResponseOptions = new() { PropertyNameCaseInsensitive = true };
        private readonly HttpClient _httpClient;
        private const string OpenRouterUrl = "https://openrouter.ai/api/v1/chat/completions";

        public AiQuestionGeneratorService() : this(SharedClient) { }

        internal AiQuestionGeneratorService(HttpClient httpClient)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        }

        private async Task<string> CallOpenRouterAsync(
            string systemPrompt, string userPrompt, int? questionCount = null, CancellationToken cancellationToken = default)
        {
            string apiKey = AppEnvironment.GetRequired("OPENROUTER_API_KEY");
            var payload = new Dictionary<string, object>
            {
                ["messages"] = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                },
                ["temperature"] = 0.3
            };
            if (questionCount is int count)
            {
                var configuredModel = AppEnvironment.GetOptional("OPENROUTER_QUESTION_MODEL");
                if (string.IsNullOrWhiteSpace(configuredModel))
                    payload["models"] = new[] { DefaultQuestionModel, FallbackQuestionModel };
                else
                    payload["model"] = configuredModel.Trim();
                payload["max_tokens"] = 512 + count * 240;
                payload["response_format"] = new { type = "json_object" };
                payload["provider"] = new { require_parameters = true };
            }
            else
            {
                payload["model"] = AppEnvironment.GetOptional("OPENROUTER_MODEL") ?? "openrouter/free";
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, OpenRouterUrl);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Add("HTTP-Referer", "https://courseguard.edu.vn");
            request.Headers.Add("X-Title", "CourseGuard AI Engine");
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(questionCount.HasValue ? 75 : 45));
            string responseBody;
            try
            {
                using var response = await _httpClient.SendAsync(request, budget.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException(
                        $"OpenRouter trả về HTTP {(int)response.StatusCode}.",
                        null, response.StatusCode);
                responseBody = await response.Content.ReadAsStringAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("AI phản hồi quá chậm. Hãy thử lại với ít câu hơn hoặc rút gọn tài liệu.", ex);
            }
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
                || !choices[0].TryGetProperty("message", out var message) || !message.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("OpenRouter không trả về nội dung. Vui lòng thử lại.");
            string text = content.GetString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException("OpenRouter không trả về nội dung. Vui lòng thử lại.");

            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                int firstNewLine = text.IndexOf('\n');
                if (firstNewLine >= 0) text = text[(firstNewLine + 1)..];
                if (text.EndsWith("```", StringComparison.Ordinal)) text = text[..^3];
            }
            return text.Trim();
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
            string rawJson = await CallOpenRouterAsync(systemPrompt, userPrompt, (int)total, cancellationToken).ConfigureAwait(false);
            return ParseQuestions(rawJson, easyCount, mediumCount, hardCount);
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

            if (questions.Count != easy + medium + hard || questions.Count(q => q.Level == "EASY") != easy
                || questions.Count(q => q.Level == "MEDIUM") != medium || questions.Count(q => q.Level == "HARD") != hard)
                throw new InvalidOperationException("AI trả về sai số lượng hoặc mức độ câu hỏi. Hãy thử lại với ít câu hơn.");
            return questions;
        }

        private static bool IsValidQuestion(AiGeneratedQuestion? question)
        {
            if (question is null || string.IsNullOrWhiteSpace(question.Content)
                || string.IsNullOrWhiteSpace(question.Explanation)
                || question.CorrectOption is not ("A" or "B" or "C" or "D"))
                return false;
            string[] options = [question.OptionA, question.OptionB, question.OptionC, question.OptionD];
            return options.All(option => !string.IsNullOrWhiteSpace(option))
                && options.Select(option => option.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4;
        }

        // ✍️ 1. AI Chấm bài Tự luận (AI Essay Grading)
        public async Task<AiEssayGradeResult> GradeEssayAsync(string questionText, string sampleAnswer, string studentSubmission, decimal maxPoints)
        {
#if !COURSEGUARD_SERVER
            if (ServerApiClient.Enabled) return await ServerApiClient.PostAsync<AiEssayGradeResult>("api/ai/grade", new { questionText, sampleAnswer, studentSubmission, maxPoints });
#endif
            if (maxPoints <= 0) throw new ArgumentOutOfRangeException(nameof(maxPoints));
            string systemPrompt = "Bạn là trợ lý chấm thi tự luận chuyên nghiệp. Hãy so sánh bài làm của sinh viên với đáp án mẫu và chấm điểm chính xác. Trả về JSON thuần túy có thuộc tính suggestedScore (số), feedback (chuỗi), strengths (chuỗi), improvements (chuỗi).";
            string userPrompt = "Đề bài: " + questionText + "\nĐáp án mẫu: " + sampleAnswer + "\nBài nộp sinh viên: " + studentSubmission + "\nĐiểm tối đa: " + maxPoints;

            string rawJson = await CallOpenRouterAsync(systemPrompt, userPrompt);
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var result = JsonSerializer.Deserialize<AiEssayGradeResult>(rawJson, options);
            if (result == null || result.SuggestedScore < 0 || result.SuggestedScore > maxPoints
                || string.IsNullOrWhiteSpace(result.Feedback))
                throw new InvalidOperationException("AI trả về kết quả chấm điểm không hợp lệ.");
            return result;
        }

        // 🤖 2. Trợ lý Học tập 24/7 (Virtual Course Tutor)
        public async Task<string> AskVirtualTutorAsync(string courseName, string lectureContext, string studentQuestion)
        {
#if !COURSEGUARD_SERVER
            if (ServerApiClient.Enabled) return await ServerApiClient.PostAsync<string>("api/ai/tutor", new { courseName, lectureContext, studentQuestion });
#endif
            string systemPrompt = "Bạn là Trợ lý Học tập AI 24/7 môn " + courseName + ". Hãy giải đáp thắc mắc của sinh viên một cách dễ hiểu, tận tâm và bám sát kiến thức giáo trình.";
            string userPrompt = "Tài liệu tham khảo môn học:\n" + lectureContext + "\n\nCâu hỏi sinh viên: " + studentQuestion;

            string answer = await CallOpenRouterAsync(systemPrompt, userPrompt);
            return answer;
        }

        // 🃏 3. Tự động Tạo Thẻ Ôn tập (AI Flashcards Generator)
        public async Task<List<AiFlashcard>> GenerateFlashcardsAsync(string lectureContent, int count = 5)
        {
#if !COURSEGUARD_SERVER
            if (ServerApiClient.Enabled) return await ServerApiClient.PostAsync<List<AiFlashcard>>("api/ai/flashcards", new { lectureContent, count });
#endif
            string systemPrompt = "Bạn là chuyên gia tổng hợp kiến thức. Hãy trích xuất các thuật ngữ và định nghĩa quan trọng nhất từ bài giảng thành bộ thẻ ghi nhớ (Flashcards). Trả về JSON thuần túy danh sách các thẻ có thuộc tính term và definition.";
            string userPrompt = "Tài liệu bài giảng:\n" + lectureContent + "\n\nHãy tạo " + count + " thẻ flashcard.";

            string rawJson = await CallOpenRouterAsync(systemPrompt, userPrompt);
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var cards = JsonSerializer.Deserialize<List<AiFlashcard>>(rawJson, options);
            if (cards == null || cards.Count == 0 || cards.Exists(c => c == null
                || string.IsNullOrWhiteSpace(c.Term) || string.IsNullOrWhiteSpace(c.Definition)))
                throw new InvalidOperationException("AI trả về flashcard không hợp lệ. Vui lòng thử lại.");
            return cards;
        }
    }
}
