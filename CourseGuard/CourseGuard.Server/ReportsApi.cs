using System.Data;
using System.Globalization;
using System.Security.Claims;
using CourseGuard.Backend.Data;
using Npgsql;

internal static class ReportsApi
{
    public static void MapReports(this RouteGroupBuilder api)
    {
        api.MapPost("/admin/reports", (ReportRequest request) =>
        {
            var reportType = request.Type; var start = request.Start; var end = request.End;
            if (end < start || end - start > TimeSpan.FromDays(3660)) return Results.BadRequest();
            string query = "";

            if (reportType == "Danh sách học viên")
            {
                query = @"
                    SELECT u.ID, u.USERNAME, u.FULL_NAME, u.EMAIL, u.CREATED_AT, u.STATUS
                    FROM USERS u
                    JOIN ROLES r ON u.ROLE_ID = r.ID
                    WHERE r.NAME = 'STUDENT'
                    AND u.CREATED_AT BETWEEN @start AND @end
                    ORDER BY u.CREATED_AT DESC";
            }
            else if (reportType == "Danh sách giảng viên")
            {
                query = @"
                    SELECT u.ID, u.USERNAME, u.FULL_NAME, u.EMAIL, u.CREATED_AT, u.STATUS
                    FROM USERS u
                    JOIN ROLES r ON u.ROLE_ID = r.ID
                    WHERE r.NAME = 'TEACHER'
                    AND u.CREATED_AT BETWEEN @start AND @end
                    ORDER BY u.CREATED_AT DESC";
            }
            else if (reportType == "Danh sách vi phạm")
            {
                query = @"
                    SELECT v.ID, u.USERNAME, u.FULL_NAME, e.TITLE AS EXAM_TITLE, v.TYPE AS VIOLATION_TYPE, v.CREATED_AT
                    FROM VIOLATIONS v
                    JOIN USERS u ON v.USER_ID = u.ID
                    LEFT JOIN EXAM_ATTEMPTS ea ON v.EXAM_ATTEMPT_ID = ea.ID
                    LEFT JOIN EXAMS e ON ea.EXAM_ID = e.ID
                    WHERE v.CREATED_AT BETWEEN @start AND @end
                    ORDER BY v.CREATED_AT DESC";
            }
            else if (reportType == "Danh sách đăng nhập")
            {
                query = @"
                    SELECT a.ID, COALESCE(u.USERNAME, 'SYSTEM') AS USERNAME, a.ACTION, a.DETAILS, a.IP_ADDRESS, a.CREATED_AT
                    FROM AUDIT_LOGS a
                    LEFT JOIN USERS u ON a.USER_ID = u.ID
                    WHERE a.ACTION = 'LOGIN'
                    AND a.CREATED_AT BETWEEN @start AND @end
                    ORDER BY a.CREATED_AT DESC";
            }
            else if (reportType == "Bảng điểm bài thi")
            {
                query = @"
                    SELECT ea.id AS attempt_id,
                           c.name AS course_name,
                           e.title AS exam_title,
                           u.full_name AS student_name,
                           ea.score AS score,
                           ea.status AS status,
                           ea.submit_time AS submit_time
                    FROM exam_attempts ea
                    JOIN exams e ON ea.exam_id = e.id
                    JOIN courses c ON e.course_id = c.id
                    JOIN users u ON ea.student_id = u.id
                    WHERE COALESCE(ea.submit_time, ea.start_time) BETWEEN @start AND @end
                    ORDER BY COALESCE(ea.submit_time, ea.start_time) DESC, ea.id DESC";
            }
            else
            {
                return Results.BadRequest();
            }

            var parameters = new Dictionary<string, (SqlDbType, object)>
            {
                { "@start", (SqlDbType.DateTime, start) },
                { "@end", (SqlDbType.DateTime, end) }
            };

            var table = DatabaseAction.ExecuteQuery(query, parameters);
            var columns = table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray();
            var rows = table.Rows.Cast<DataRow>().Select(row => columns.Select(c => row[c] == DBNull.Value ? null : Convert.ToString(row[c], CultureInfo.InvariantCulture)).ToArray()).ToArray();
            return Results.Ok(new { columns, rows });
        }).RequireAuthorization(p => p.RequireRole("ADMIN"));

        api.MapPost("/admin/exam-scores/update", async (UpdateExamScoreRequest request, HttpContext ctx, CourseGuardDbContext db, CancellationToken ct) =>
        {
            if (request.AttemptId <= 0)
                return Results.BadRequest();
            if (request.Score.HasValue && (double.IsNaN(request.Score.Value) || double.IsInfinity(request.Score.Value) || request.Score.Value < 0 || request.Score.Value > 10))
                return Results.BadRequest();

            await using var conn = db.CreateConnection();
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand(@"
                UPDATE exam_attempts
                SET score = @score
                WHERE id = @id
                  AND UPPER(COALESCE(status, '')) IN ('SUBMITTED', 'COMPLETED', 'GRADED')", conn);
            cmd.Parameters.AddWithValue("id", request.AttemptId);
            cmd.Parameters.AddWithValue("score", request.Score.HasValue ? request.Score.Value : DBNull.Value);

            bool updated = await cmd.ExecuteNonQueryAsync(ct) > 0;
            if (updated)
            {
                int actorId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
                string scoreText = request.Score.HasValue ? request.Score.Value.ToString(CultureInfo.InvariantCulture) : "null";
                db.LogUserActivity(actorId, "ADMIN_UPDATE_EXAM_SCORE", $"attempt={request.AttemptId};score={scoreText}", ctx.Connection.RemoteIpAddress?.ToString() ?? "");
            }

            return Results.Ok(updated);
        }).RequireAuthorization(p => p.RequireRole("ADMIN"));
    }

    internal record ReportRequest(string Type, DateTime Start, DateTime End);
    internal record UpdateExamScoreRequest(int AttemptId, double? Score);
}
