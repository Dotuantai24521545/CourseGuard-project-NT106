using System;

namespace CourseGuard.Backend.Models
{
    public class AttendanceLogModel
    {
        public int Id { get; set; }
        public int StudentId { get; set; }
        public int SessionId { get; set; }
        public string StudentName { get; set; } = string.Empty;
        public string CourseName { get; set; } = string.Empty;
        public string SessionTitle { get; set; } = string.Empty;
        public DateTime JoinedAt { get; set; }
        public DateTime? LeftAt { get; set; }
        public int DurationMinutes { get; set; }
        public bool IsValid { get; set; }
        public DateTime CreatedAt { get; set; }

        /// <summary>Total minutes in class a student needs for the session to count.</summary>
        public const int ValidMinutes = 30;

        /// <summary>How many times the student entered the class in this session.</summary>
        public int JoinCount { get; set; } = 1;

        /// <summary>The student is still in the class, which is still open.</summary>
        public bool IsInClass { get; set; }
    }
}
