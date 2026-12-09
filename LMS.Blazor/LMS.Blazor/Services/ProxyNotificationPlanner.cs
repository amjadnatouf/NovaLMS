using LMS.Shared.DTOs.Notification;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;

namespace LMS.Blazor.Services;

/// <summary>One notification and exactly who should receive it.</summary>
public sealed record NotificationDelivery(
    LiveNotificationDto Notification,
    IReadOnlyCollection<string> Roles,
    IReadOnlyCollection<string> UserIds);

/// <summary>
/// Decides, before a mutating request is forwarded to the API, who must be notified once it succeeds.
/// Planning happens up front so that deletes can still resolve their course / enrolled students.
///
/// Audience rules:
///  * Students only hear about courses they are enrolled in (or changes made to their own account/enrollment).
///  * Teachers hear about the courses they teach; Admins hear about everything administrative.
///  * The user who made the change is excluded at publish time.
/// </summary>
public sealed class ProxyNotificationPlanner
{
    private static readonly string[] Admins = ["Admin"];
    private static readonly string[] Staff = ["Admin", "Teacher"];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ProxyNotificationPlanner> _logger;

    public ProxyNotificationPlanner(IHttpClientFactory httpClientFactory, ILogger<ProxyNotificationPlanner> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task<IReadOnlyList<NotificationDelivery>> PlanAsync(
        HttpRequest request,
        string endpoint,
        string accessToken,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
            return [];

        try
        {
            var run = new PlanRun(_httpClientFactory.CreateClient("LmsApiClient"), request, endpoint, accessToken, user, ct);
            return await run.BuildAsync();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Notifications are best-effort and must never break the proxied request.
            _logger.LogWarning(ex, "Could not plan live notifications for {Method} {Endpoint}.", request.Method, endpoint);
            return [];
        }
    }

    private sealed record CourseInfo(int Id, string Name, IReadOnlyList<string> TeacherIds);

    private sealed class PlanRun
    {
        private readonly HttpClient _client;
        private readonly HttpRequest _request;
        private readonly string _token;
        private readonly CancellationToken _ct;
        private readonly string _method;
        private readonly string[] _segs;
        private readonly string[] _lower;
        private readonly string _actor;
        private readonly Dictionary<string, JsonElement?> _cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<NotificationDelivery> _out = [];

        public PlanRun(HttpClient client, HttpRequest request, string endpoint, string token, ClaimsPrincipal user, CancellationToken ct)
        {
            _client = client;
            _request = request;
            _token = token;
            _ct = ct;
            _method = request.Method.ToUpperInvariant();
            _segs = endpoint.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            _lower = _segs.Select(s => s.ToLowerInvariant()).ToArray();
            _actor = user.Identity?.Name ?? "Someone";
        }

        private bool IsPost => _method == "POST";
        private bool IsDelete => _method == "DELETE";
        private bool IsUpdate => _method is "PUT" or "PATCH";

        public async Task<IReadOnlyList<NotificationDelivery>> BuildAsync()
        {
            if (_lower.Length < 2 || _lower[0] != "api")
                return _out;

            switch (_lower[1])
            {
                case "users": await PlanUsersAsync(); break;
                case "courses": await PlanCoursesAsync(); break;
                case "modules": await PlanModulesAsync(); break;
                case "activities": await PlanActivitiesAsync(); break;
                case "documents": await PlanDocumentsAsync(); break;
                case "submissions": await PlanSubmissionsAsync(); break;
            }

            return _out;
        }

        // ---------------------------------------------------------------- users / enrollment

        private async Task PlanUsersAsync()
        {
            // PUT api/users/{userId}/enroll/{courseId}
            if (_segs.Length == 5 && _lower[3] == "enroll" && IsUpdate && int.TryParse(_segs[4], out var enrollCourseId))
            {
                var userId = _segs[2];
                var course = await GetCourseAsync(enrollCourseId);
                var courseName = course?.Name ?? "a course";
                var studentName = await GetUserNameAsync(userId) ?? "a student";

                Add(new LiveNotificationDto
                {
                    Title = "Enrolled in a course",
                    Message = $"{_actor} enrolled you in {courseName}.",
                    Category = "Enrollment",
                    ActorName = _actor,
                    LinkUrl = $"/courses/{enrollCourseId}"
                }, users: [userId]);

                Add(new LiveNotificationDto
                {
                    Title = "Student enrolled",
                    Message = $"{_actor} enrolled {studentName} in {courseName}.",
                    Category = "Enrollment",
                    ActorName = _actor,
                    LinkUrl = "/teacher/students"
                }, roles: Admins, users: course?.TeacherIds);
                return;
            }

            // PUT api/users/{userId}/remove-course[?courseId=1]
            if (_segs.Length == 4 && _lower[3] == "remove-course" && IsUpdate)
            {
                var userId = _segs[2];
                CourseInfo? course = null;
                if (int.TryParse(_request.Query["courseId"], out var removeCourseId))
                    course = await GetCourseAsync(removeCourseId);

                var courseLabel = course?.Name ?? (removeCourseId > 0 ? "a course" : "all of your courses");
                var studentName = await GetUserNameAsync(userId) ?? "a student";

                Add(new LiveNotificationDto
                {
                    Title = "Removed from course",
                    Message = $"{_actor} removed you from {courseLabel}.",
                    Category = "Enrollment",
                    ActorName = _actor,
                    LinkUrl = "/student/overview"
                }, users: [userId]);

                Add(new LiveNotificationDto
                {
                    Title = "Student unenrolled",
                    Message = course is null
                        ? $"{_actor} removed {studentName} from their courses."
                        : $"{_actor} removed {studentName} from {course.Name}.",
                    Category = "Enrollment",
                    ActorName = _actor,
                    LinkUrl = "/teacher/students"
                }, roles: Admins, users: course?.TeacherIds);
                return;
            }

            // PUT / DELETE api/users/{teacherId}/teach/{courseId}
            if (_segs.Length == 5 && _lower[3] == "teach" && (IsUpdate || IsDelete) && int.TryParse(_segs[4], out var teachCourseId))
            {
                var teacherId = _segs[2];
                var course = await GetCourseAsync(teachCourseId);
                var courseName = course?.Name ?? "a course";

                Add(new LiveNotificationDto
                {
                    Title = IsDelete ? "Course responsibility removed" : "New course responsibility",
                    Message = IsDelete
                        ? $"{_actor} removed you as teacher of {courseName}."
                        : $"{_actor} made you responsible for {courseName}.",
                    Category = "Course",
                    ActorName = _actor,
                    LinkUrl = IsDelete ? "/teacher" : $"/admin/courses/{teachCourseId}/details"
                }, users: [teacherId]);
                return;
            }

            // PUT api/users/{teacherId}/teaching-courses
            if (_segs.Length == 4 && _lower[3] == "teaching-courses" && IsUpdate)
            {
                Add(new LiveNotificationDto
                {
                    Title = "Course responsibilities updated",
                    Message = $"{_actor} updated the courses you are responsible for.",
                    Category = "Course",
                    ActorName = _actor,
                    LinkUrl = "/teacher"
                }, users: [_segs[2]]);
                return;
            }

            // DELETE / PUT api/users/{userId}
            if (_segs.Length == 3 && (IsDelete || IsUpdate))
            {
                var userId = _segs[2];
                var name = await GetUserNameAsync(userId) ?? "a user";

                Add(new LiveNotificationDto
                {
                    Title = IsDelete ? "Account removed" : "Account updated",
                    Message = IsDelete
                        ? $"{_actor} removed your account. You will be signed out shortly."
                        : $"{_actor} updated your account (role or course assignments).",
                    Category = "User",
                    ActorName = _actor,
                    LinkUrl = IsDelete ? null : "/"
                }, users: [userId]);

                Add(new LiveNotificationDto
                {
                    Title = IsDelete ? "User deleted" : "User updated",
                    Message = $"{_actor} {(IsDelete ? "deleted" : "updated")} {name}.",
                    Category = "User",
                    ActorName = _actor,
                    LinkUrl = "/admin/users"
                }, roles: Admins);
                return;
            }

            // POST api/users
            if (_segs.Length == 2 && IsPost)
            {
                var body = await ReadBodyAsync();
                var name = Str(body, "name") ?? Str(body, "email") ?? "a new user";
                Add(new LiveNotificationDto
                {
                    Title = "User created",
                    Message = $"{_actor} created an account for {name}.",
                    Category = "User",
                    ActorName = _actor,
                    LinkUrl = "/admin/users"
                }, roles: Admins);
            }
        }

        // ---------------------------------------------------------------- courses

        private async Task PlanCoursesAsync()
        {
            if (_segs.Length == 2 && IsPost)
            {
                var body = await ReadBodyAsync();
                var name = Str(body, "name") ?? "a new course";
                Add(new LiveNotificationDto
                {
                    Title = "New course",
                    Message = $"{_actor} created {name}.",
                    Category = "Course",
                    ActorName = _actor,
                    LinkUrl = "/admin/courses"
                }, roles: Staff);
                return;
            }

            if (_segs.Length == 3 && (IsUpdate || IsDelete) && int.TryParse(_segs[2], out var courseId))
            {
                var course = await GetCourseAsync(courseId);
                var name = course?.Name ?? "A course";

                await NotifyCourseAsync(
                    courseId, course, "Course",
                    title: IsDelete ? "Course removed" : "Course updated",
                    message: IsDelete ? $"{_actor} removed {name}." : $"{_actor} updated {name}.",
                    studentLink: IsDelete ? "/student/overview" : $"/courses/{courseId}",
                    staffLink: IsDelete ? "/admin/courses" : $"/admin/courses/{courseId}/details");
            }
        }

        // ---------------------------------------------------------------- modules

        private async Task PlanModulesAsync()
        {
            int? courseId = null;
            string? moduleName = null;
            int? moduleId = null;

            if (_segs.Length == 2 && IsPost)
            {
                var body = await ReadBodyAsync();
                courseId = Int(body, "courseId");
                moduleName = Str(body, "name");
            }
            else if (_segs.Length == 3 && (IsUpdate || IsDelete) && int.TryParse(_segs[2], out var id))
            {
                moduleId = id;
                var module = await GetApiAsync($"api/modules/{id}");
                courseId = Int(module, "courseId");
                moduleName = Str(module, "name");
            }

            if (courseId is null)
                return;

            var course = await GetCourseAsync(courseId.Value);
            var label = moduleName is null ? "a module" : $"module \"{moduleName}\"";
            var courseName = course?.Name ?? "your course";
            var verb = IsPost ? "added" : IsDelete ? "removed" : "updated";
            var preposition = IsDelete ? "from" : IsPost ? "to" : "in";

            await NotifyCourseAsync(
                courseId.Value, course, "Module",
                title: IsPost ? "New module" : IsDelete ? "Module removed" : "Module updated",
                message: $"{_actor} {verb} {label} {preposition} {courseName}.",
                studentLink: $"/courses/{courseId}",
                staffLink: moduleId is not null && !IsDelete
                    ? $"/admin/modules/{moduleId}/details"
                    : $"/admin/courses/{courseId}/details");
        }

        // ---------------------------------------------------------------- activities

        private async Task PlanActivitiesAsync()
        {
            int? moduleId = null;
            int? activityId = null;
            string? activityName = null;

            if (_segs.Length == 2 && IsPost)
            {
                var body = await ReadBodyAsync();
                moduleId = Int(body, "moduleId");
                activityName = Str(body, "name");
            }
            else if (_segs.Length == 3 && (IsUpdate || IsDelete) && int.TryParse(_segs[2], out var id))
            {
                activityId = id;
                var activity = await GetApiAsync($"api/activities/{id}");
                moduleId = Int(activity, "moduleId");
                activityName = Str(activity, "name");
            }

            var courseId = await GetCourseIdForModuleAsync(moduleId);
            if (courseId is null)
                return;

            var course = await GetCourseAsync(courseId.Value);
            var label = activityName is null ? "an activity" : $"\"{activityName}\"";
            var courseName = course?.Name ?? "your course";
            var verb = IsPost ? "added" : IsDelete ? "removed" : "updated";
            var preposition = IsDelete ? "from" : IsPost ? "to" : "in";

            await NotifyCourseAsync(
                courseId.Value, course, "Activity",
                title: IsPost ? "New activity" : IsDelete ? "Activity removed" : "Activity updated",
                message: $"{_actor} {verb} {label} {preposition} {courseName}.",
                studentLink: activityId is not null && !IsDelete ? $"/activities/{activityId}/details" : $"/courses/{courseId}",
                staffLink: activityId is not null && !IsDelete
                    ? $"/admin/activities/{activityId}/details"
                    : moduleId is not null ? $"/admin/modules/{moduleId}/details" : $"/admin/courses/{courseId}/details");
        }

        // ---------------------------------------------------------------- documents

        private async Task PlanDocumentsAsync()
        {
            JsonElement? doc = null;

            if (_segs.Length == 2 && IsPost)
                doc = await ReadBodyAsync();
            else if (_segs.Length == 3 && (IsUpdate || IsDelete) && int.TryParse(_segs[2], out var id))
                doc = await GetApiAsync($"api/documents/{id}");

            if (doc is null)
                return;

            // Submission attachments are private; the submission notifications cover them.
            if (Int(doc, "submissionId") is not null)
                return;

            var courseId = Int(doc, "courseId")
                ?? await GetCourseIdForModuleAsync(Int(doc, "moduleId"))
                ?? await GetCourseIdForActivityAsync(Int(doc, "activityId"));

            var name = Str(doc, "displayName") ?? Str(doc, "name");
            var label = name is null ? "a document" : $"\"{name}\"";
            var verb = IsPost ? "uploaded" : IsDelete ? "removed" : "updated";

            if (courseId is null)
            {
                Add(new LiveNotificationDto
                {
                    Title = "Document library updated",
                    Message = $"{_actor} {verb} {label}.",
                    Category = "Document",
                    ActorName = _actor,
                    LinkUrl = "/admin/documents"
                }, roles: Staff);
                return;
            }

            var course = await GetCourseAsync(courseId.Value);
            await NotifyCourseAsync(
                courseId.Value, course, "Document",
                title: IsPost ? "New course material" : "Course material updated",
                message: $"{_actor} {verb} {label} in {course?.Name ?? "your course"}.",
                studentLink: $"/courses/{courseId}",
                staffLink: "/admin/documents");
        }

        // ---------------------------------------------------------------- submissions

        private async Task PlanSubmissionsAsync()
        {
            // POST api/submissions  -> teachers of the course
            if (_segs.Length == 2 && IsPost)
            {
                var body = await ReadBodyAsync();
                var activityId = Int(body, "activityId");
                var (activityName, course) = await GetActivityContextAsync(activityId);

                AddForTeachers(course, new LiveNotificationDto
                {
                    Title = "Submission received",
                    Message = $"{_actor} submitted {Quote(activityName, "an assignment")}{InCourse(course)}.",
                    Category = "Submission",
                    ActorName = _actor,
                    LinkUrl = activityId is null ? null : $"/admin/activities/{activityId}/details"
                });
                return;
            }

            if (_segs.Length < 3 || !int.TryParse(_segs[2], out var submissionId))
                return;

            var isComment = _segs.Length == 4 && _lower[3] == "comment" && IsPost;
            var isUpdate = _segs.Length == 3 && IsUpdate;
            if (!isComment && !isUpdate)
                return;

            var submission = await GetApiAsync($"api/submissions/{submissionId}");
            var studentId = Str(submission, "studentId");
            var subActivityId = Int(submission, "activityId");
            var (name, subCourse) = await GetActivityContextAsync(subActivityId);
            var what = Quote(name, "an assignment");

            if (!string.IsNullOrWhiteSpace(studentId))
            {
                Add(new LiveNotificationDto
                {
                    Title = isComment ? "New feedback" : "Submission updated",
                    Message = isComment
                        ? $"{_actor} commented on your submission for {what}."
                        : $"{_actor} updated your submission for {what}.",
                    Category = "Submission",
                    ActorName = _actor,
                    LinkUrl = subActivityId is null ? null : $"/activities/{subActivityId}/details"
                }, users: [studentId]);
            }

            AddForTeachers(subCourse, new LiveNotificationDto
            {
                Title = isComment ? "New comment on a submission" : "Submission updated",
                Message = isComment
                    ? $"{_actor} commented on a submission for {what}{InCourse(subCourse)}."
                    : $"{_actor} updated a submission for {what}{InCourse(subCourse)}.",
                Category = "Submission",
                ActorName = _actor,
                LinkUrl = subActivityId is null ? null : $"/admin/activities/{subActivityId}/details"
            });
        }

        // ---------------------------------------------------------------- audience helpers

        /// <summary>Students enrolled in the course get one message; the course's teachers and Admins another.</summary>
        private async Task NotifyCourseAsync(
            int courseId, CourseInfo? course, string category,
            string title, string message, string studentLink, string staffLink)
        {
            var students = await GetCourseStudentIdsAsync(courseId);
            if (students.Count > 0)
            {
                Add(new LiveNotificationDto
                {
                    Title = title,
                    Message = message,
                    Category = category,
                    ActorName = _actor,
                    LinkUrl = studentLink
                }, users: students);
            }

            Add(new LiveNotificationDto
            {
                Title = title,
                Message = message,
                Category = category,
                ActorName = _actor,
                LinkUrl = staffLink
            }, roles: Admins, users: course?.TeacherIds);
        }

        private void AddForTeachers(CourseInfo? course, LiveNotificationDto notification)
        {
            if (course is { TeacherIds.Count: > 0 })
                Add(notification, users: course.TeacherIds);
            else
                Add(notification, roles: ["Teacher"]); // course/teachers unknown: fall back to all teachers
        }

        private void Add(LiveNotificationDto notification, IEnumerable<string>? roles = null, IEnumerable<string>? users = null) =>
            _out.Add(new NotificationDelivery(notification, roles?.ToArray() ?? [], users?.ToArray() ?? []));

        private static string Quote(string? name, string fallback) => name is null ? fallback : $"\"{name}\"";

        private static string InCourse(CourseInfo? course) => course is null ? "" : $" in {course.Name}";

        // ---------------------------------------------------------------- API lookups (with the actor's token)

        private async Task<CourseInfo?> GetCourseAsync(int courseId)
        {
            var json = await GetApiAsync($"api/courses/{courseId}");
            if (json is null)
                return null;

            var teacherIds = Prop(json, "teacherIds") is { ValueKind: JsonValueKind.Array } arr
                ? arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : [];

            return new CourseInfo(courseId, Str(json, "name") ?? $"course #{courseId}", teacherIds);
        }

        private async Task<IReadOnlyList<string>> GetCourseStudentIdsAsync(int courseId)
        {
            var json = await GetApiAsync($"api/users/course/{courseId}");
            if (json is not { ValueKind: JsonValueKind.Array } arr)
                return [];

            return arr.EnumerateArray()
                .Select(u => Str(u, "id"))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .ToList();
        }

        private async Task<string?> GetUserNameAsync(string userId)
        {
            var json = await GetApiAsync($"api/users/{Uri.EscapeDataString(userId)}");
            return Str(json, "name") ?? Str(json, "email");
        }

        private async Task<int?> GetCourseIdForModuleAsync(int? moduleId)
        {
            if (moduleId is null)
                return null;
            return Int(await GetApiAsync($"api/modules/{moduleId}"), "courseId");
        }

        private async Task<int?> GetCourseIdForActivityAsync(int? activityId)
        {
            if (activityId is null)
                return null;
            return await GetCourseIdForModuleAsync(Int(await GetApiAsync($"api/activities/{activityId}"), "moduleId"));
        }

        private async Task<(string? ActivityName, CourseInfo? Course)> GetActivityContextAsync(int? activityId)
        {
            if (activityId is null)
                return (null, null);

            var activity = await GetApiAsync($"api/activities/{activityId}");
            var courseId = await GetCourseIdForModuleAsync(Int(activity, "moduleId"));
            var course = courseId is null ? null : await GetCourseAsync(courseId.Value);
            return (Str(activity, "name"), course);
        }

        private async Task<JsonElement?> GetApiAsync(string path)
        {
            if (_cache.TryGetValue(path, out var cached))
                return cached;

            JsonElement? result = null;
            using var message = new HttpRequestMessage(HttpMethod.Get, path);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

            using var response = await _client.SendAsync(message, _ct);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(_ct);
                try
                {
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: _ct);
                    result = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                }
            }

            _cache[path] = result;
            return result;
        }

        /// <summary>Reads the incoming JSON or form body without consuming it (the proxy forwards it afterwards).</summary>
        private async Task<JsonElement?> ReadBodyAsync()
        {
            if (_request.HasFormContentType)
            {
                var form = await _request.ReadFormAsync(_ct);
                var values = form.ToDictionary(f => f.Key, f => f.Value.ToString());
                return JsonSerializer.SerializeToElement(values);
            }

            if (!(_request.ContentLength > 0) && !_request.Headers.ContainsKey("Transfer-Encoding"))
                return null;

            _request.EnableBuffering();
            _request.Body.Position = 0;
            try
            {
                using var doc = await JsonDocument.ParseAsync(_request.Body, cancellationToken: _ct);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
            finally
            {
                _request.Body.Position = 0;
            }
        }

        // ---------------------------------------------------------------- JSON helpers (case-insensitive)

        private static JsonElement? Prop(JsonElement? element, string name)
        {
            if (element is not { ValueKind: JsonValueKind.Object } obj)
                return null;

            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                    return p.Value;
            }
            return null;
        }

        private static string? Str(JsonElement? element, string name) =>
            Prop(element, name) is { ValueKind: JsonValueKind.String } v && !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString()
                : null;

        private static int? Int(JsonElement? element, string name) =>
            Prop(element, name) switch
            {
                { ValueKind: JsonValueKind.Number } n when n.TryGetInt32(out var i) => i,
                { ValueKind: JsonValueKind.String } s when int.TryParse(s.GetString(), out var i) => i,
                _ => null
            };
    }
}
