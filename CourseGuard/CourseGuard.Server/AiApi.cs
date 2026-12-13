using System.Net;
using System.Text.Json;
using CourseGuard.Backend.Services;
internal static class AiApi
{
    public static void MapAi(this RouteGroupBuilder api)
    {
        var group=api.MapGroup("/ai").RequireRateLimiting("ai");
        group.MapPost("/questions", async (Questions r, CancellationToken ct) =>
            await ExecuteAiAsync(() => new AiQuestionGeneratorService()
                .GenerateQuestionsAsync(r.TopicContent, r.EasyCount, r.MediumCount, r.HardCount, ct)))
            .RequireAuthorization(p=>p.RequireRole("TEACHER","ADMIN"));
        group.MapPost("/grade", async (Grade r, CancellationToken ct) =>
        {
            if(!Text(r.QuestionText)||!Text(r.SampleAnswer)||!Text(r.StudentSubmission)||r.MaxPoints<=0||r.MaxPoints>100) return Results.BadRequest();
            return await ExecuteAiAsync(() => new AiQuestionGeneratorService().GradeEssayAsync(r.QuestionText,r.SampleAnswer,r.StudentSubmission,r.MaxPoints,ct));
        }).RequireAuthorization(p=>p.RequireRole("TEACHER","ADMIN"));
        group.MapPost("/tutor", async (Tutor r, CancellationToken ct) =>
        {
            if(!Text(r.CourseName)||!Text(r.LectureContext)||!Text(r.StudentQuestion))return Results.BadRequest();
            return await ExecuteAiAsync(() => new AiQuestionGeneratorService().AskVirtualTutorAsync(r.CourseName,r.LectureContext,r.StudentQuestion,ct));
        });
        group.MapPost("/flashcards", async (Cards r, CancellationToken ct) =>
        {
            if(!Text(r.LectureContent)||r.Count is <1 or >30)return Results.BadRequest();
            return await ExecuteAiAsync(() => new AiQuestionGeneratorService().GenerateFlashcardsAsync(r.LectureContent,r.Count,ct));
        });
    }

    private static async Task<IResult> ExecuteAiAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (TimeoutException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: 504);
        }
        catch (HttpRequestException ex)
        {
            int statusCode = ex.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => 429,
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => 503,
                _ => 502
            };
            var error = ex.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "OpenRouter đang quá tải lượt gọi miễn phí trên tất cả model dự phòng. Vui lòng thử lại sau ít phút.",
                HttpStatusCode.PaymentRequired => "Model đang chọn yêu cầu tín dụng OpenRouter.",
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Máy chủ chưa có quyền gọi model trên OpenRouter (kiểm tra OPENROUTER_API_KEY).",
                _ => "Không nhận được phản hồi hợp lệ từ OpenRouter dù đã thử các model dự phòng. Hãy thử lại sau."
            };
            return Results.Json(new { error }, statusCode: statusCode);
        }
        catch (JsonException)
        {
            return Results.Json(new { error = "AI trả về dữ liệu không hợp lệ. Vui lòng thử lại." }, statusCode: 502);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: 502);
        }
    }
    private static bool Text(string value)=>!string.IsNullOrWhiteSpace(value)&&value.Length<=30000;
    internal record Questions(string TopicContent,int EasyCount,int MediumCount,int HardCount);
    internal record Grade(string QuestionText,string SampleAnswer,string StudentSubmission,decimal MaxPoints);
    internal record Tutor(string CourseName,string LectureContext,string StudentQuestion);
    internal record Cards(string LectureContent,int Count);
}
