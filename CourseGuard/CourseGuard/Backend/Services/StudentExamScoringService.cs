namespace CourseGuard.Backend.Services
{
    public readonly record struct StudentExamScoringQuestion(int QuestionId, string CorrectOption, decimal Points);

    public sealed record StudentExamScoreResult(int CorrectCount, int TotalQuestions, double Score);

    public static class StudentExamScoringService
    {
        public static StudentExamScoreResult Calculate(
            IEnumerable<StudentExamScoringQuestion> questions,
            IReadOnlyDictionary<int, string> answers)
        {
            int correctCount = 0;
            decimal score = 0;
            int totalQuestions = 0;
            decimal totalPoints = 0;
            decimal? firstWeight = null;
            bool evenlyWeighted = true;

            foreach (StudentExamScoringQuestion question in questions)
            {
                totalQuestions++;
                totalPoints += question.Points;
                firstWeight ??= question.Points;
                evenlyWeighted &= question.Points == firstWeight;
                if (!answers.TryGetValue(question.QuestionId, out string? answer))
                    continue;

                if (IsCorrect(question, answer))
                {
                    correctCount++;
                    score += question.Points;
                }
            }

            // Older exams store the same rounded 10/N weight on every question.
            // Recover the intended ten-point scale without changing custom weights.
            if (evenlyWeighted && totalPoints > 0 && totalPoints != 10
                && (firstWeight == Math.Round(10m / totalQuestions, 2, MidpointRounding.AwayFromZero)
                    || firstWeight == Math.Round(10m / totalQuestions, 1, MidpointRounding.AwayFromZero)))
                score = 10m * correctCount / totalQuestions;

            return new StudentExamScoreResult(correctCount, totalQuestions,
                (double)Math.Round(score, 2, MidpointRounding.AwayFromZero));
        }

        public static bool IsCorrect(StudentExamScoringQuestion question, string? answer)
        {
            return !string.IsNullOrWhiteSpace(answer)
                && string.Equals(
                    NormalizeOption(answer),
                    NormalizeOption(question.CorrectOption),
                    StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeOption(string? option)
        {
            return (option ?? string.Empty).Trim().ToUpperInvariant();
        }
    }
}
