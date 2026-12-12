using System.Net;
using System.Text.Json;
using CourseGuard.Backend.Services;
internal static class AiApi
{
    public static void MapAi(this RouteGroupBuilder api)
    {
        var group=api.MapGroup("/ai").RequireRateLimiting("ai");
        group.MapPost("/questions", async (Questions r, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await new AiQuestionGeneratorService()
                    .GenerateQuestionsAsync(r.TopicContent, r.EasyCount, r.MediumCount, r.HardCount, ct));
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
                var error = ex.StatusCode switch
                {
                    HttpStatusCode.TooManyRequests => "OpenRouter đang giới hạn lượt tạo câu hỏi. Hãy thử lại sau.",
                    HttpStatusCode.PaymentRequired => "Model đang chọn yêu cầu tín dụng OpenRouter.",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Máy chủ chưa có quyền gọi model trên OpenRouter.",
                    _ => "OpenRouter chưa thể tạo câu hỏi. Hãy thử lại sau hoặc kiểm tra cấu hình model trên máy chủ."
                };
                return Results.Json(new { error }, statusCode: 502);
            }
            catch (JsonException)
            {
                return Results.Json(new { error = "AI trả về dữ liệu câu hỏi không hợp lệ. Vui lòng thử lại." }, statusCode: 502);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 502);
            }
        }).RequireAuthorization(p=>p.RequireRole("TEACHER","ADMIN"));
        group.MapPost("/grade", async (Grade r) =>
        {
            if(!Text(r.QuestionText)||!Text(r.SampleAnswer)||!Text(r.StudentSubmission)||r.MaxPoints<=0||r.MaxPoints>100) return Results.BadRequest();
            return Results.Ok(await new AiQuestionGeneratorService().GradeEssayAsync(r.QuestionText,r.SampleAnswer,r.StudentSubmission,r.MaxPoints));
        }).RequireAuthorization(p=>p.RequireRole("TEACHER","ADMIN"));
        group.MapPost("/tutor", async (Tutor r) =>
        {
            if(!Text(r.CourseName)||!Text(r.LectureContext)||!Text(r.StudentQuestion))return Results.BadRequest();
            return Results.Ok(await new AiQuestionGeneratorService().AskVirtualTutorAsync(r.CourseName,r.LectureContext,r.StudentQuestion));
        });
        group.MapPost("/flashcards", async (Cards r) =>
        {
            if(!Text(r.LectureContent)||r.Count is <1 or >30)return Results.BadRequest();
            return Results.Ok(await new AiQuestionGeneratorService().GenerateFlashcardsAsync(r.LectureContent,r.Count));
        });
    }
    private static bool Text(string value)=>!string.IsNullOrWhiteSpace(value)&&value.Length<=30000;
    internal record Questions(string TopicContent,int EasyCount,int MediumCount,int HardCount);
    internal record Grade(string QuestionText,string SampleAnswer,string StudentSubmission,decimal MaxPoints);
    internal record Tutor(string CourseName,string LectureContext,string StudentQuestion);
    internal record Cards(string LectureContent,int Count);
}
