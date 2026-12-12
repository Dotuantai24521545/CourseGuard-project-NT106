using CourseGuard.Backend.Models;

namespace CourseGuard.Backend.Services
{
    public static class ExamScoringService
    {
        public static decimal CalculateScore(IEnumerable<TeacherExamQuestionModel> questions, IReadOnlyDictionary<int, string> selectedOptions)
        {
            return (decimal)StudentExamScoringService.Calculate(
                questions.Select(question => new StudentExamScoringQuestion(question.Id, question.CorrectOption, question.Points)),
                selectedOptions).Score;
        }

    }
}
