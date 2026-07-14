using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MySqlConnector;
using SistemaExperto.Core;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;
var app = builder.Build();
var motor = new MotorInferencia();
var db = new UserStore(configuration);
var sessions = new ConcurrentDictionary<string, SessionUser>();
var httpClient = new HttpClient
{
    Timeout = TimeSpan.FromSeconds(ReadPositiveInt(configuration["MiniMax:TimeoutSeconds"] ?? Environment.GetEnvironmentVariable("MINIMAX_TIMEOUT_SECONDS"), 120))
};

db.Initialize();

var bootstrapAdminUser = Environment.GetEnvironmentVariable("NUTRIMOTION_ADMIN_USER");
var bootstrapAdminPassword = Environment.GetEnvironmentVariable("NUTRIMOTION_ADMIN_PASSWORD");
var bootstrapAdminName = Environment.GetEnvironmentVariable("NUTRIMOTION_ADMIN_NAME") ?? "Administrador";
if (!string.IsNullOrWhiteSpace(bootstrapAdminUser) &&
    !string.IsNullOrWhiteSpace(bootstrapAdminPassword) &&
    bootstrapAdminPassword.Length >= 12)
{
    db.EnsureUserAccount(bootstrapAdminName, bootstrapAdminUser, bootstrapAdminPassword, "admin");
}

app.UseStaticFiles();

app.MapGet("/", () => Results.Content(SiteContent.Html, "text/html; charset=utf-8"));
app.MapGet("/api/usuarios", () => UsuariosDemo.Todos);
app.MapGet("/api/reglas", () => CatalogoReglas.Todas);
app.MapPost("/api/recomendar", (PerfilUsuario usuario) => motor.Evaluar(usuario));
app.MapPost("/api/auth/register", (RegisterRequest request, HttpResponse response) =>
{
    if (string.IsNullOrWhiteSpace(request.Nombre) ||
        string.IsNullOrWhiteSpace(request.Usuario) ||
        string.IsNullOrWhiteSpace(request.Clave) ||
        request.Clave.Length < 8)
    {
        return Results.BadRequest(new { mensaje = "Completa nombre y usuario; la contraseña debe tener al menos 8 caracteres." });
    }

    var user = db.CreateUser(request.Nombre.Trim(), request.Usuario.Trim(), request.Clave, "user", request.Correo?.Trim(), request.Telefono?.Trim());
    if (user is null)
    {
        return Results.Conflict(new { mensaje = "Ese usuario ya existe." });
    }

    var token = CreateSession(sessions, db, user);
    SetAuthCookie(response, token);
    return Results.Ok(new AuthResponse(true, token, user.Nombre, user.Usuario, user.Rol, user.Correo, user.Telefono));
});
app.MapPost("/api/auth/login", (LoginRequest request, HttpResponse response) =>
{
    var user = db.ValidateUser(request.Usuario.Trim(), request.Clave);
    if (user is null)
    {
        return Results.Unauthorized();
    }

    var token = CreateSession(sessions, db, user);
    SetAuthCookie(response, token);
    return Results.Ok(new AuthResponse(true, token, user.Nombre, user.Usuario, user.Rol, user.Correo, user.Telefono));
});
app.MapGet("/api/profile", (HttpRequest request) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    var user = db.GetUserById(sessionUser.Id);
    if (user is null)
    {
        return Results.Unauthorized();
    }

    return Results.Ok(new ProfileResponse(user.Nombre, user.Usuario, user.Rol, user.Correo, user.Telefono, db.GetProfileJson(user.Id)));
});
app.MapPut("/api/profile", (HttpRequest request, ProfileUpdateRequest profile) =>
{
    if (!TryGetSession(request, sessions, db, out var token, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(profile.Nombre) || string.IsNullOrWhiteSpace(profile.Usuario))
    {
        return Results.BadRequest(new { mensaje = "Nombre y usuario son obligatorios." });
    }

    var profileJson = profile.Perfil.ValueKind == JsonValueKind.Undefined ? "{}" : profile.Perfil.GetRawText();
    var user = db.UpdateUserAndProfile(sessionUser.Id, profile.Nombre.Trim(), profile.Usuario.Trim(), profile.Correo?.Trim(), profile.Telefono?.Trim(), profile.Clave, profileJson);
    if (user is null)
    {
        return Results.Conflict(new { mensaje = "Ese usuario ya existe." });
    }

    sessions[token] = new SessionUser(user.Id, user.Nombre, user.Usuario, user.Rol, user.Correo, user.Telefono);
    return Results.Ok(new ProfileSaveResponse(true, token, user.Nombre, user.Usuario, user.Rol, user.Correo, user.Telefono, db.GetProfileJson(user.Id)));
});
app.MapGet("/api/meals/today", (HttpRequest request, string? date) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    return Results.Ok(db.GetMealLogs(sessionUser.Id, string.IsNullOrWhiteSpace(date) ? DateTime.Now.ToString("yyyy-MM-dd") : date));
});
app.MapPost("/api/meals/log", (HttpRequest request, MealLogRequest meal) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(meal.Date) || string.IsNullOrWhiteSpace(meal.MealKey))
    {
        return Results.BadRequest(new { mensaje = "Falta fecha o platillo." });
    }

    db.SaveMealLog(sessionUser.Id, meal);
    return Results.Ok(db.GetMealLogs(sessionUser.Id, meal.Date));
});
app.MapGet("/api/meals/generated", (HttpRequest request, string? date, int? days) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    var endDate = string.IsNullOrWhiteSpace(date) ? DateTime.Now.ToString("yyyy-MM-dd") : date;
    var rangeDays = Math.Clamp(days ?? 7, 1, 30);
    return Results.Ok(db.GetGeneratedMeals(sessionUser.Id, endDate, rangeDays));
});
app.MapPost("/api/meals/generated", (HttpRequest request, GeneratedMealRequest meal) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(meal.Date) || string.IsNullOrWhiteSpace(meal.MealKey) || string.IsNullOrWhiteSpace(meal.Name))
    {
        return Results.BadRequest(new { mensaje = "Falta fecha, tipo o nombre del platillo." });
    }

    db.SaveGeneratedMeal(sessionUser.Id, meal);
    return Results.Ok(db.GetGeneratedMeals(sessionUser.Id, meal.Date, 30));
});
app.MapGet("/api/exercise/logs", (HttpRequest request, string? date, int? days) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    var endDate = string.IsNullOrWhiteSpace(date) ? DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : date;
    var rangeDays = Math.Clamp(days ?? 30, 1, 90);
    return Results.Ok(db.GetExerciseLogs(sessionUser.Id, endDate, rangeDays));
});
app.MapPost("/api/exercise/log", (HttpRequest request, ExerciseLogRequest log) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(log.Date) || string.IsNullOrWhiteSpace(log.ExerciseKey) || string.IsNullOrWhiteSpace(log.Title))
    {
        return Results.BadRequest(new { mensaje = "Falta fecha, clave o ejercicio." });
    }

    db.SaveExerciseLog(sessionUser.Id, log);
    return Results.Ok(db.GetExerciseLogs(sessionUser.Id, log.Date, 30));
});
app.MapGet("/api/workouts/generated", (HttpRequest request, string? date, int? days) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    var endDate = string.IsNullOrWhiteSpace(date) ? DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : date;
    var rangeDays = Math.Clamp(days ?? 7, 1, 30);
    return Results.Ok(db.GetGeneratedWorkouts(sessionUser.Id, endDate, rangeDays));
});
app.MapPost("/api/workouts/generated", (HttpRequest request, GeneratedWorkoutRequest workout) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(workout.Date) || string.IsNullOrWhiteSpace(workout.Title) || string.IsNullOrWhiteSpace(workout.RoutineText))
    {
        return Results.BadRequest(new { mensaje = "Falta fecha, título o rutina." });
    }

    db.SaveGeneratedWorkout(sessionUser.Id, workout);
    return Results.Ok(db.GetGeneratedWorkouts(sessionUser.Id, workout.Date, 1));
});
app.MapGet("/api/recipes/generated", (HttpRequest request, string? date, int? days) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    var endDate = string.IsNullOrWhiteSpace(date) ? DateTime.Now.ToString("yyyy-MM-dd") : date;
    var rangeDays = Math.Clamp(days ?? 30, 1, 90);
    return Results.Ok(db.GetGeneratedRecipes(sessionUser.Id, endDate, rangeDays));
});
app.MapPost("/api/recipes/generated", (HttpRequest request, GeneratedRecipeRequest recipe) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(recipe.Date) || string.IsNullOrWhiteSpace(recipe.Title) || string.IsNullOrWhiteSpace(recipe.Text))
    {
        return Results.BadRequest(new { mensaje = "Falta fecha, título o receta." });
    }

    db.SaveGeneratedRecipe(sessionUser.Id, recipe);
    return Results.Ok(db.GetGeneratedRecipes(sessionUser.Id, recipe.Date, 30));
});
app.MapGet("/api/streak", (HttpRequest request, string? date) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    var endDate = ParseDateOrToday(date);
    const int historyDays = 60;
    var startDate = endDate.AddDays(-(historyDays - 1));
    var generated = db.GetGeneratedMeals(sessionUser.Id, endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), historyDays);
    var logs = db.GetMealLogsRange(sessionUser.Id, startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    var consumed = logs.Where(item => item.Consumed).ToArray();
    var generatedByDate = generated.GroupBy(item => item.Date).ToDictionary(group => group.Key, group => group.ToArray());
    var consumedByDate = consumed.GroupBy(item => item.Date).ToDictionary(group => group.Key, group => group.ToArray());

    var days = Enumerable.Range(0, historyDays)
        .Select(offset => endDate.AddDays(-offset))
        .Select(day =>
        {
            var id = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            generatedByDate.TryGetValue(id, out var dayGenerated);
            consumedByDate.TryGetValue(id, out var dayConsumed);
            dayGenerated ??= [];
            dayConsumed ??= [];
            var generatedKeys = dayGenerated.Select(item => item.MealKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var consumedKeys = dayConsumed.Select(item => item.MealKey).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var consumedGenerated = generatedKeys.Count(key => consumedKeys.Contains(key, StringComparer.OrdinalIgnoreCase));
            var percent = generatedKeys.Length == 0 ? 0 : Math.Min(100, (int)Math.Round(consumedGenerated * 100.0 / generatedKeys.Length));
            var perfect = generatedKeys.Length >= 4 && generatedKeys.All(key => consumedKeys.Contains(key, StringComparer.OrdinalIgnoreCase));
            return new StreakDay(
                id,
                day.ToString("dddd", new CultureInfo("es-MX")),
                generatedKeys.Length,
                consumedGenerated,
                percent,
                dayConsumed.Sum(item => item.Kcal),
                dayConsumed.Sum(item => item.Protein),
                perfect);
        })
        .ToArray();

    var today = days[0];
    var currentStart = today.Perfect ? 0 : 1;
    var currentStreak = 0;
    for (var i = currentStart; i < days.Length && days[i].Perfect; i++)
    {
        currentStreak++;
    }

    var bestStreak = 0;
    var running = 0;
    foreach (var day in days.Reverse())
    {
        running = day.Perfect ? running + 1 : 0;
        bestStreak = Math.Max(bestStreak, running);
    }

    var perfectDays = days.Count(day => day.Perfect);
    var totalConsumedMeals = consumed.Length;
    var generatedDays = generated.Select(item => item.Date).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    var unlocks = new List<(string Key, string Title, string Detail)>();
    if (perfectDays >= 1) unlocks.Add(("primer_100", "Primer día al 100%", "Completaste todos los platillos de un día."));
    if (currentStreak >= 3 || bestStreak >= 3) unlocks.Add(("racha_3", "Racha de 3 días", "Tres días completos seguidos."));
    if (currentStreak >= 7 || bestStreak >= 7) unlocks.Add(("racha_7", "Semana perfecta", "Siete días completos seguidos."));
    if (totalConsumedMeals >= 12) unlocks.Add(("comidas_12", "12 platillos registrados", "Doce platillos marcados como consumidos."));
    if (generatedDays >= 7) unlocks.Add(("plan_7", "Semana planeada", "Tuviste platillos generados durante siete días."));

    foreach (var unlock in unlocks)
    {
        db.EnsureAchievement(sessionUser.Id, unlock.Key, unlock.Title, unlock.Detail);
    }

    var achievements = db.GetAchievements(sessionUser.Id);
    var bestDays = days.Where(day => day.Perfect).OrderByDescending(day => day.Date).Take(6).ToArray();
    var recentDays = days.Take(7).ToArray();
    var message = currentStreak > 0
        ? $"Vas con {currentStreak} día{(currentStreak == 1 ? "" : "s")} de racha. Sigue cerrando tus platillos."
        : "Todavía no hay racha activa. Completa desayuno, comida, cena y lunch para encenderla.";

    return Results.Ok(new StreakResponse(currentStreak, bestStreak, perfectDays, totalConsumedMeals, bestDays, recentDays, achievements, message));
});
app.MapGet("/api/app-state", (HttpRequest request) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    return Results.Ok(db.GetAppState(sessionUser.Id));
});
app.MapPut("/api/app-state", (HttpRequest request, AppStateSaveRequest state) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    if (string.IsNullOrWhiteSpace(state.Key))
    {
        return Results.BadRequest(new { mensaje = "Falta clave de estado." });
    }

    var json = state.Value.ValueKind == JsonValueKind.Undefined ? "null" : state.Value.GetRawText();
    db.SaveAppState(sessionUser.Id, state.Key.Trim(), json);
    return Results.Ok(db.GetAppState(sessionUser.Id));
});
app.MapDelete("/api/app-state/{key}", (HttpRequest request, string key) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser))
    {
        return Results.Unauthorized();
    }

    db.DeleteAppState(sessionUser.Id, key);
    return Results.Ok(db.GetAppState(sessionUser.Id));
});
app.MapPost("/api/auth/logout", (HttpRequest request, HttpResponse response) =>
{
    var token = ExtractBearerToken(request);
    if (!string.IsNullOrWhiteSpace(token))
    {
      sessions.TryRemove(token, out _);
      db.DeleteSessionToken(token);
    }
    ClearAuthCookie(response);
    return Results.Ok(new { loggedOut = true });
});
app.MapPost("/api/admin/login", (LoginRequest request, HttpResponse response) =>
{
    var user = db.ValidateUser(request.Usuario.Trim(), request.Clave);
    if (user is null || user.Rol != "admin")
    {
        return Results.Unauthorized();
    }

    var token = CreateSession(sessions, db, user);
    SetAuthCookie(response, token);
    return Results.Ok(new AuthResponse(true, token, user.Nombre, user.Usuario, user.Rol, user.Correo, user.Telefono));
});
app.MapGet("/api/admin/consola", (HttpRequest request) =>
{
    if (!IsAdmin(request, sessions, db))
    {
        return Results.Unauthorized();
    }

    var stats = db.GetStats();
    var lineas = new List<string>
    {
        "Panel administrativo listo.",
        $"Usuarios registrados: {stats.TotalUsuarios}",
        $"Administradores: {stats.TotalAdmins}",
        $"Sesiones activas: {stats.SesionesActivas}",
        $"Tokens estimados usados: {stats.TokensEstimados}",
        "Consola asistida por ChatGPT activa.",
        "Ejemplos:",
        "- dame la rutina de hoy de usuario_demo",
        "- cambia el teléfono de usuario_demo a 555clave-segura567",
        "- consulta los platillos de usuario_demo",
        "- crea usuario prueba con contraseña clave-segura",
        "- borra usuario prueba"
    };

    return Results.Ok(new AdminConsole(
        lineas,
        UsuariosDemo.Todos.Count,
        CatalogoReglas.Todas.Count,
        CatalogoReglas.Todas.Count,
        stats.TotalUsuarios,
        stats.TotalAdmins,
        stats.SesionesActivas,
        stats.PlatillosGenerados,
        stats.PlatillosConsumidos,
        stats.RutinasRegistradas,
        stats.AiRequests,
        stats.TokensEstimados,
        db.ListUserSummaries(12)));
});
app.MapPost("/api/admin/command", async (HttpRequest request, AdminCommandRequest command, CancellationToken cancellationToken) =>
{
    if (!TryGetSession(request, sessions, db, out _, out var sessionUser) || sessionUser.Rol != "admin")
    {
        return Results.Unauthorized();
    }

    var rawCommand = command.Command.Trim();
    if (string.IsNullOrWhiteSpace(rawCommand))
    {
        rawCommand = "ayuda";
    }
    if (string.Equals(rawCommand, "clear", StringComparison.OrdinalIgnoreCase) || string.Equals(rawCommand, "limpiar", StringComparison.OrdinalIgnoreCase))
    {
        return Results.Ok(new AdminCommandResponse(["CLEAR"]));
    }

    var shortcut = TryAdminShortcut(rawCommand, db);
    if (shortcut is not null)
    {
        return Results.Ok(new AdminCommandResponse(shortcut));
    }

    try
    {
        var prompt = BuildAdminCommandPrompt(rawCommand, command.History ?? [], db.ListUserSummaries(120));
        var interpreted = await CallOpenAiResponse(
            httpClient,
            configuration,
            "admin-command",
            "Eres un router de consola administrativa. Responde SOLO JSON valido. No uses markdown, no expliques, no ejecutes SQL.",
            prompt,
            900,
            cancellationToken);
        db.SaveAiUsage(new AiUsageLog("openai", "/api/admin/command", interpreted.Model, interpreted.InputTokens, interpreted.OutputTokens, true));
        using var document = ParseAdminActionJson(interpreted.Text);
        var lines = await ExecuteAdminAction(document.RootElement, rawCommand, sessionUser, db, httpClient, configuration, cancellationToken);
        return Results.Ok(new AdminCommandResponse(lines));
    }
    catch (Exception ex)
    {
        return Results.Ok(new AdminCommandResponse([
            "No pude completar la acción administrativa.",
            ex.Message,
            "Ejemplos: dame la rutina de hoy de usuario_demo | cambia el teléfono de usuario_demo a 555clave-segura567 | lista usuarios | borra usuario prueba"
        ]));
    }
});
app.MapPost("/api/ia/plan", async (AiPlanRequest request, CancellationToken cancellationToken) =>
{
    var stopwatch = Stopwatch.StartNew();
    var apiKey = configuration["MiniMax:ApiKey"] ?? Environment.GetEnvironmentVariable("MINIMAX_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        return Results.Problem("Falta configurar la API.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var baseUrl = (configuration["MiniMax:BaseUrl"] ?? Environment.GetEnvironmentVariable("MINIMAX_BASE_URL") ?? "https://api.minimax.io/v1").TrimEnd('/');
    var model = configuration["MiniMax:Model"] ?? Environment.GetEnvironmentVariable("MINIMAX_MODEL") ?? "MiniMax-M2.7";
    var maxTokens = ReadPositiveInt(configuration["MiniMax:MaxTokens"] ?? Environment.GetEnvironmentVariable("MINIMAX_MAX_TOKENS"), 8192);
    var compactMaxTokens = ReadPositiveInt(configuration["MiniMax:CompactMaxTokens"] ?? Environment.GetEnvironmentVariable("MINIMAX_COMPACT_MAX_TOKENS"), 8192);
    var prompt = request.Compacto ? BuildCompactAiPrompt(request) : BuildAiPrompt(request);

    using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    message.Content = new StringContent(JsonSerializer.Serialize(new
    {
        model,
        messages = new object[]
        {
            new { role = "system", content = request.Compacto ? "Responde solo un objeto JSON valido. El primer caracter debe ser { y el ultimo }. No uses markdown, no expliques, no uses <think>." : "Eres un asistente de nutricion y entrenamiento dentro de una app de bienestar. Entrega solo la respuesta final, sin razonamiento interno, sin etiquetas <think>, sin mencionar proveedores de IA ni detalles tecnicos, sin diagnosticar enfermedades. Responde en espanol, claro y accionable. Maximo 10 lineas salvo que pidan una rutina semanal." },
            new { role = "user", content = prompt }
        },
        temperature = request.Compacto ? 0.15 : 0.35,
        max_tokens = request.Compacto ? compactMaxTokens : maxTokens,
        stream = false
    }), Encoding.UTF8, "application/json");

    try
    {
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            return Results.Problem("No se pudo completar la consulta.", statusCode: StatusCodes.Status502BadGateway);
        }

        var content = TryExtractAiContent(body);
        var clean = SanitizeAiText(content);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return Results.Problem("La respuesta llegó vacía.", statusCode: StatusCodes.Status502BadGateway);
        }
        db.SaveAiUsage(new AiUsageLog("minimax", "/api/ia/plan", model, EstimateTokens(prompt), EstimateTokens(clean), true));
        return Results.Ok(new AiPlanResponse(true, clean, $"Listo en {stopwatch.Elapsed.TotalSeconds:0.0} s."));
    }
    catch (TaskCanceledException)
    {
        return Results.Problem("La consulta tardó demasiado.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch
    {
        return Results.Problem("Sin conexión con el servicio.", statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapPost("/api/ia/receta", async (AiPlanRequest request, CancellationToken cancellationToken) =>
{
    var stopwatch = Stopwatch.StartNew();
    var apiKey = configuration["OpenAI:ApiKey"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        return Results.Problem("Falta configurar la API de recetas.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var baseUrl = (configuration["OpenAI:BaseUrl"] ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1").TrimEnd('/');
    var model = configuration["OpenAI:Model"] ?? Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.4-mini";
    var maxTokens = ReadPositiveInt(configuration["OpenAI:MaxTokens"] ?? Environment.GetEnvironmentVariable("OPENAI_MAX_TOKENS"), 1200);
    var prompt = BuildRecipePrompt(request);

    using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses");
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    message.Content = new StringContent(JsonSerializer.Serialize(new
    {
        model,
        instructions = "Eres un chef-nutriologo dentro de una app. Responde en espanol, directo, sin markdown pesado, sin mencionar APIs ni proveedores. Entrega solo la receta final con ingredientes, cantidades simples, preparacion breve y una linea final de ingredientes para comprar.",
        input = prompt,
        max_output_tokens = maxTokens,
        store = false
    }), Encoding.UTF8, "application/json");

    try
    {
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = TryExtractApiError(body) ?? "No se pudo generar la receta.";
            var statusCode = (int)response.StatusCode == StatusCodes.Status429TooManyRequests
                ? StatusCodes.Status429TooManyRequests
                : StatusCodes.Status502BadGateway;
            return Results.Problem(detail, statusCode: statusCode);
        }

        var content = TryExtractAiContent(body) ?? TryExtractResponsesContent(body);
        var clean = SanitizeAiText(content);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return Results.Problem("La receta llegó vacía.", statusCode: StatusCodes.Status502BadGateway);
        }

        db.SaveAiUsage(new AiUsageLog("openai", "/api/ia/receta", model, EstimateTokens(prompt), EstimateTokens(clean), true));
        return Results.Ok(new AiPlanResponse(true, clean, $"Receta lista en {stopwatch.Elapsed.TotalSeconds:0.0} s."));
    }
    catch (TaskCanceledException)
    {
        return Results.Problem("La receta tardó demasiado.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch
    {
        return Results.Problem("Sin conexión con el servicio de recetas.", statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapPost("/api/ia/compras", async (AiPlanRequest request, CancellationToken cancellationToken) =>
{
    var stopwatch = Stopwatch.StartNew();
    var apiKey = configuration["OpenAI:ApiKey"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        return Results.Problem("Falta configurar la API de lista de compra.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var baseUrl = (configuration["OpenAI:BaseUrl"] ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1").TrimEnd('/');
    var model = configuration["OpenAI:Model"] ?? Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.4-mini";
    var maxTokens = ReadPositiveInt(configuration["OpenAI:ShoppingMaxTokens"] ?? Environment.GetEnvironmentVariable("OPENAI_SHOPPING_MAX_TOKENS"), 900);
    var prompt = BuildShoppingPrompt(request);

    using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses");
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    message.Content = new StringContent(JsonSerializer.Serialize(new
    {
        model,
        instructions = "Eres un asistente de compras para una app de nutricion. Responde en espanol. Entrega solo lista de compra agrupada, con cantidades caseras. No des receta, pasos, explicaciones, proveedores ni detalles tecnicos.",
        input = prompt,
        max_output_tokens = maxTokens,
        store = false
    }), Encoding.UTF8, "application/json");

    try
    {
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = TryExtractApiError(body) ?? "No se pudo generar la lista de compra.";
            var statusCode = (int)response.StatusCode == StatusCodes.Status429TooManyRequests
                ? StatusCodes.Status429TooManyRequests
                : StatusCodes.Status502BadGateway;
            return Results.Problem(detail, statusCode: statusCode);
        }

        var content = TryExtractAiContent(body) ?? TryExtractResponsesContent(body);
        var clean = SanitizeAiText(content);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return Results.Problem("La lista llegó vacía.", statusCode: StatusCodes.Status502BadGateway);
        }

        db.SaveAiUsage(new AiUsageLog("openai", "/api/ia/compras", model, EstimateTokens(prompt), EstimateTokens(clean), true));
        return Results.Ok(new AiPlanResponse(true, clean, $"Lista lista en {stopwatch.Elapsed.TotalSeconds:0.0} s."));
    }
    catch (TaskCanceledException)
    {
        return Results.Problem("La lista tardó demasiado.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch
    {
        return Results.Problem("Sin conexión con el servicio de lista de compra.", statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapPost("/api/ia/ejercicio", async (AiPlanRequest request, CancellationToken cancellationToken) =>
{
    var stopwatch = Stopwatch.StartNew();
    var apiKey = configuration["OpenAI:ApiKey"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        return Results.Problem("Falta configurar la API de ejercicio.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var baseUrl = (configuration["OpenAI:BaseUrl"] ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1").TrimEnd('/');
    var model = configuration["OpenAI:Model"] ?? Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.4-mini";
    var maxTokens = ReadPositiveInt(configuration["OpenAI:ExerciseMaxTokens"] ?? Environment.GetEnvironmentVariable("OPENAI_EXERCISE_MAX_TOKENS"), 600);
    var prompt = BuildExerciseMetricsPrompt(request);

    using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses");
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    message.Content = new StringContent(JsonSerializer.Serialize(new
    {
        model,
        instructions = "Calcula metricas de ejercicio para una app deportiva. Responde SOLO un objeto JSON valido, sin markdown ni texto extra. Campos obligatorios: calories,kilometers,muscleScore,durationMinutes,summary.",
        input = prompt,
        max_output_tokens = maxTokens,
        store = false
    }), Encoding.UTF8, "application/json");

    try
    {
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = TryExtractApiError(body) ?? "No se pudieron calcular las métricas.";
            var statusCode = (int)response.StatusCode == StatusCodes.Status429TooManyRequests
                ? StatusCodes.Status429TooManyRequests
                : StatusCodes.Status502BadGateway;
            return Results.Problem(detail, statusCode: statusCode);
        }

        var content = TryExtractAiContent(body) ?? TryExtractResponsesContent(body);
        var clean = SanitizeAiText(content);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return Results.Problem("Las métricas llegaron vacías.", statusCode: StatusCodes.Status502BadGateway);
        }

        db.SaveAiUsage(new AiUsageLog("openai", "/api/ia/ejercicio", model, EstimateTokens(prompt), EstimateTokens(clean), true));
        return Results.Ok(new AiPlanResponse(true, clean, $"Métricas listas en {stopwatch.Elapsed.TotalSeconds:0.0} s."));
    }
    catch (TaskCanceledException)
    {
        return Results.Problem("El cálculo tardó demasiado.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch
    {
        return Results.Problem("Sin conexión con el servicio de ejercicio.", statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapPost("/api/ia/rutina-detalles", async (AiPlanRequest request, CancellationToken cancellationToken) =>
{
    var stopwatch = Stopwatch.StartNew();
    var apiKey = configuration["OpenAI:ApiKey"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        return Results.Problem("Falta configurar la API de rutina.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var baseUrl = (configuration["OpenAI:BaseUrl"] ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1").TrimEnd('/');
    var model = configuration["OpenAI:Model"] ?? Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.4-mini";
    var maxTokens = ReadPositiveInt(configuration["OpenAI:WorkoutDetailsMaxTokens"] ?? Environment.GetEnvironmentVariable("OPENAI_WORKOUT_DETAILS_MAX_TOKENS"), 2600);
    var prompt = BuildWorkoutDetailsPrompt(request);

    using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses");
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    message.Content = new StringContent(JsonSerializer.Serialize(new
    {
        model,
        instructions = "Eres entrenador personal dentro de una app. Responde SOLO JSON valido, sin markdown ni texto extra. Genera instrucciones especificas para cada ejercicio recibido, en el mismo orden.",
        input = prompt,
        max_output_tokens = maxTokens,
        store = false
    }), Encoding.UTF8, "application/json");

    try
    {
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = TryExtractApiError(body) ?? "No se pudieron generar las instrucciones.";
            var statusCode = (int)response.StatusCode == StatusCodes.Status429TooManyRequests
                ? StatusCodes.Status429TooManyRequests
                : StatusCodes.Status502BadGateway;
            return Results.Problem(detail, statusCode: statusCode);
        }

        var content = TryExtractAiContent(body) ?? TryExtractResponsesContent(body);
        var clean = SanitizeAiText(content);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return Results.Problem("Las instrucciones llegaron vacías.", statusCode: StatusCodes.Status502BadGateway);
        }

        db.SaveAiUsage(new AiUsageLog("openai", "/api/ia/rutina-detalles", model, EstimateTokens(prompt), EstimateTokens(clean), true));
        return Results.Ok(new AiPlanResponse(true, clean, $"Instrucciones listas en {stopwatch.Elapsed.TotalSeconds:0.0} s."));
    }
    catch (TaskCanceledException)
    {
        return Results.Problem("Las instrucciones tardaron demasiado.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch
    {
        return Results.Problem("Sin conexión con el servicio de rutina.", statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapPost("/api/ia/receta-minimax", async (AiPlanRequest request, CancellationToken cancellationToken) =>
{
    var stopwatch = Stopwatch.StartNew();
    var apiKey = configuration["MiniMax:ApiKey"] ?? Environment.GetEnvironmentVariable("MINIMAX_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        return Results.Problem("Falta configurar la API de recetas.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var baseUrl = (configuration["MiniMax:BaseUrl"] ?? Environment.GetEnvironmentVariable("MINIMAX_BASE_URL") ?? "https://api.minimax.io/v1").TrimEnd('/');
    var model = configuration["MiniMax:Model"] ?? Environment.GetEnvironmentVariable("MINIMAX_MODEL") ?? "MiniMax-M2.7";
    var maxTokens = ReadPositiveInt(configuration["MiniMax:RecipeMaxTokens"] ?? Environment.GetEnvironmentVariable("MINIMAX_RECIPE_MAX_TOKENS"), 4096);
    var prompt = BuildRecipePrompt(request);

    using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    message.Content = new StringContent(JsonSerializer.Serialize(new
    {
        model,
        messages = new object[]
        {
            new { role = "system", content = "Eres un chef-nutriologo dentro de una app. Entrega una receta completa en espanol, con ingredientes, cantidades caseras, preparacion clara, nota nutricional e ingredientes para comprar. No menciones APIs ni detalles tecnicos." },
            new { role = "user", content = prompt }
        },
        temperature = 0.35,
        max_tokens = maxTokens,
        stream = false
    }), Encoding.UTF8, "application/json");

    try
    {
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return Results.Problem("No se pudo generar la receta.", statusCode: StatusCodes.Status502BadGateway);
        }

        var content = TryExtractAiContent(body);
        var clean = SanitizeAiText(content);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return Results.Problem("La receta llegó vacía.", statusCode: StatusCodes.Status502BadGateway);
        }

        db.SaveAiUsage(new AiUsageLog("minimax", "/api/ia/receta-minimax", model, EstimateTokens(prompt), EstimateTokens(clean), true));
        return Results.Ok(new AiPlanResponse(true, clean, $"Receta lista en {stopwatch.Elapsed.TotalSeconds:0.0} s."));
    }
    catch (TaskCanceledException)
    {
        return Results.Problem("La receta tardó demasiado.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch
    {
        return Results.Problem("Sin conexión con el servicio de recetas.", statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapPost("/api/ia/platillo", async (AiPlanRequest request, CancellationToken cancellationToken) =>
{
    var stopwatch = Stopwatch.StartNew();
    var apiKey = configuration["OpenAI:ApiKey"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        return Results.Problem("Falta configurar la API de platillos.", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var baseUrl = (configuration["OpenAI:BaseUrl"] ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1").TrimEnd('/');
    var model = configuration["OpenAI:Model"] ?? Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.4-mini";
    var maxTokens = ReadPositiveInt(configuration["OpenAI:DishMaxTokens"] ?? Environment.GetEnvironmentVariable("OPENAI_DISH_MAX_TOKENS"), 900);
    var prompt = BuildCompactAiPrompt(request);

    using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses");
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    message.Content = new StringContent(JsonSerializer.Serialize(new
    {
        model,
        instructions = "Genera un solo platillo para una app nutricional. Responde solo un objeto JSON valido. El primer caracter debe ser { y el ultimo }. Campos obligatorios: key,name,detail,kcal,protein,carbs,fat,tag. No uses markdown, no explicaciones, no receta.",
        input = prompt,
        max_output_tokens = maxTokens,
        store = false
    }), Encoding.UTF8, "application/json");

    try
    {
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = TryExtractApiError(body) ?? "No se pudo generar el platillo.";
            var statusCode = (int)response.StatusCode == StatusCodes.Status429TooManyRequests
                ? StatusCodes.Status429TooManyRequests
                : StatusCodes.Status502BadGateway;
            return Results.Problem(detail, statusCode: statusCode);
        }

        var content = TryExtractAiContent(body) ?? TryExtractResponsesContent(body);
        var clean = SanitizeAiText(content);
        if (string.IsNullOrWhiteSpace(clean))
        {
            return Results.Problem("El platillo llegó vacío.", statusCode: StatusCodes.Status502BadGateway);
        }

        db.SaveAiUsage(new AiUsageLog("openai", "/api/ia/platillo", model, EstimateTokens(prompt), EstimateTokens(clean), true));
        return Results.Ok(new AiPlanResponse(true, clean, $"Platillo listo en {stopwatch.Elapsed.TotalSeconds:0.0} s."));
    }
    catch (TaskCanceledException)
    {
        return Results.Problem("El platillo tardó demasiado.", statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch
    {
        return Results.Problem("Sin conexión con el servicio de platillos.", statusCode: StatusCodes.Status502BadGateway);
    }
});

app.Run();

static string CreateSession(ConcurrentDictionary<string, SessionUser> sessions, UserStore db, DbUser user)
{
    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    sessions[token] = new SessionUser(user.Id, user.Nombre, user.Usuario, user.Rol, user.Correo, user.Telefono);
    db.SaveSessionToken(token, user.Id);
    return token;
}

static void SetAuthCookie(HttpResponse response, string token)
{
    response.Cookies.Append("nutri_token", token, new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = response.HttpContext.Request.IsHttps,
        MaxAge = TimeSpan.FromDays(30),
        Path = "/"
    });
}

static void ClearAuthCookie(HttpResponse response)
{
    response.Cookies.Delete("nutri_token", new CookieOptions
    {
        SameSite = SameSiteMode.Lax,
        Secure = response.HttpContext.Request.IsHttps,
        Path = "/"
    });
}

static bool IsAdmin(HttpRequest request, ConcurrentDictionary<string, SessionUser> sessions, UserStore db)
{
    return TryGetSession(request, sessions, db, out _, out var user) && user.Rol == "admin";
}

static bool TryGetSession(HttpRequest request, ConcurrentDictionary<string, SessionUser> sessions, UserStore db, out string token, out SessionUser user)
{
    token = ExtractBearerToken(request);
    user = null!;
    if (string.IsNullOrWhiteSpace(token))
    {
        return false;
    }

    if (sessions.TryGetValue(token, out user!))
    {
        return true;
    }

    var dbUser = db.GetUserBySessionToken(token);
    if (dbUser is null)
    {
        return false;
    }

    user = new SessionUser(dbUser.Id, dbUser.Nombre, dbUser.Usuario, dbUser.Rol, dbUser.Correo, dbUser.Telefono);
    sessions[token] = user;
    return true;
}

static string ExtractBearerToken(HttpRequest request)
{
    var header = request.Headers.Authorization.ToString();
    if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
    {
        return header["Bearer ".Length..].Trim();
    }

    return request.Cookies.TryGetValue("nutri_token", out var token) ? token.Trim() : string.Empty;
}

static DateTime ParseDateOrToday(string? value)
{
    return DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
        ? parsed.Date
        : DateTime.Today;
}

static string BuildAiPrompt(AiPlanRequest request)
{
    return $"""
    Perfil:
    Nombre: {request.Usuario.Nombre}
    Objetivo: {request.Usuario.Objetivo}
    Nivel: {request.Usuario.Nivel}
    Dieta: {request.Usuario.Dieta}
    Lesion: {request.Usuario.Lesion}
    Lugar: {request.Usuario.Lugar}
    Minutos: {request.Usuario.Minutos}
    Equipo: {request.Usuario.Equipo}
    Edad: {request.Usuario.Edad}

    Recomendaciones base:
    {string.Join("\n", request.Recomendaciones.Select(r => "- " + r))}

    Instrucciones:
    - Responde exactamente a la seccion o pregunta solicitada.
    - Si piden receta, entrega una sola receta con ingredientes, cantidades y preparacion breve.
    - Si piden compras, entrega lista de compra corta y ordenada.
    - Si piden entrenamiento, entrega calentamiento y rutina del dia; solo incluye semana completa si la solicitan.
    - Si piden plan de hoy, toma en cuenta dia/hora y comidas ya registradas.
    - Si hay lesion, agrega una nota breve de seguridad.
    """;
}

static string BuildCompactAiPrompt(AiPlanRequest request)
{
    return string.Join("\n", request.Recomendaciones);
}

static string BuildRecipePrompt(AiPlanRequest request)
{
    return $"""
    Perfil:
    Objetivo: {request.Usuario.Objetivo}
    Nivel: {request.Usuario.Nivel}
    Dieta: {request.Usuario.Dieta}
    Lesion: {request.Usuario.Lesion}
    Lugar: {request.Usuario.Lugar}
    Minutos disponibles: {request.Usuario.Minutos}
    Edad: {request.Usuario.Edad}

    Solicitud:
    {string.Join("\n", request.Recomendaciones.Select(r => "- " + r))}

    Formato:
    Receta: nombre corto
    Ingredientes: lista breve con cantidades caseras
    Preparacion: 3 a 5 pasos cortos
    Nota nutricional: 1 linea
    Ingredientes para comprar: lista separada por comas
    """;
}

static string BuildShoppingPrompt(AiPlanRequest request)
{
    return $"""
    Perfil:
    Objetivo: {request.Usuario.Objetivo}
    Nivel: {request.Usuario.Nivel}
    Dieta: {request.Usuario.Dieta}

    Solicitud:
    {string.Join("\n", request.Recomendaciones.Select(r => "- " + r))}

    Formato obligatorio:
    Proteina:
    - item con cantidad
    Carbohidratos:
    - item con cantidad
    Verduras y fruta:
    - item con cantidad
    Extras:
    - item con cantidad

    Reglas:
    - No escribas preparacion.
    - No escribas receta.
    - No incluyas articulos que no se usen para el platillo solicitado.
    """;
}

static string BuildExerciseMetricsPrompt(AiPlanRequest request)
{
    return $$"""
    Perfil:
    Objetivo: {{request.Usuario.Objetivo}}
    Nivel: {{request.Usuario.Nivel}}
    Lesion: {{request.Usuario.Lesion}}
    Lugar: {{request.Usuario.Lugar}}
    Minutos disponibles: {{request.Usuario.Minutos}}
    Equipo: {{request.Usuario.Equipo}}
    Edad: {{request.Usuario.Edad}}

    Bloque marcado como hecho:
    {{string.Join("\n", request.Recomendaciones.Select(r => "- " + r))}}

    Devuelve JSON estricto:
    {
      "calories": 120,
      "kilometers": 0,
      "muscleScore": 0.8,
      "durationMinutes": 12,
      "summary": "Bloque registrado con carga moderada."
    }

    Reglas:
    - calories debe ser entero.
    - kilometers puede ser 0 para fuerza, movilidad o calentamiento sin distancia.
    - muscleScore usa puntos estimados de estimulo muscular de 0 a 5.
    - durationMinutes debe coincidir con el bloque realizado.
    - summary maximo 120 caracteres.
    """;
}

static string BuildWorkoutDetailsPrompt(AiPlanRequest request)
{
    return $$"""
    Perfil:
    Objetivo: {{request.Usuario.Objetivo}}
    Nivel: {{request.Usuario.Nivel}}
    Lesion: {{request.Usuario.Lesion}}
    Lugar: {{request.Usuario.Lugar}}
    Minutos disponibles: {{request.Usuario.Minutos}}
    Equipo: {{request.Usuario.Equipo}}
    Edad: {{request.Usuario.Edad}}

    Rutina y ejercicios:
    {{string.Join("\n", request.Recomendaciones.Select(r => "- " + r))}}

    Devuelve JSON estricto con esta forma:
    {
      "items": [
        {
          "index": 1,
          "guideTitle": "Cómo hacerlo bien",
          "steps": ["paso concreto 1", "paso concreto 2", "paso concreto 3"],
          "breathing": "respiración o ritmo",
          "rest": "descanso o pausa recomendada",
          "watchout": "error común o señal de alerta",
          "adjustment": "adaptación para nivel principiante o molestia"
        }
      ]
    }

    Reglas:
    - Devuelve exactamente un item por cada ejercicio recibido, en el mismo orden.
    - Cada steps debe ser específico del ejercicio, no genérico.
    - No repitas el mismo texto entre ejercicios.
    - Si es running o ciclismo, habla de ritmo, técnica, cadencia, respiración y recuperación.
    - Si es fuerza, habla de postura, recorrido, control, descanso y técnica.
    - Si es calentamiento o descarga, explica movilidad/activación/estiramiento concreto.
    - Texto breve: cada campo máximo 120 caracteres.
    - No menciones IA, proveedores, base de datos ni que estás generando.
    """;
}

static string BuildAdminCommandPrompt(string command, IReadOnlyList<string> history, IReadOnlyList<AdminUserSummary> users)
{
    var userDirectory = users.Count == 0
        ? "Sin usuarios registrados."
        : string.Join("\n", users.Select(user => $"- id={user.Id}; usuario={user.Usuario}; nombre={user.Nombre}; rol={user.Rol}; correo={user.Correo ?? "-"}; telefono={user.Telefono ?? "-"}"));
    var historyText = history.Count == 0 ? "Sin historial en esta consola." : string.Join("\n", history.TakeLast(8).Select(item => "- " + item));
    return $$$"""
    Comando escrito por admin:
    {{{command}}}

    Historial reciente de la consola:
    {{{historyText}}}

    Usuarios disponibles:
    {{{userDirectory}}}

    Devuelve SOLO JSON con una de estas acciones permitidas:
    {"action":"answer","message":"respuesta corta para saludo o pregunta general de admin"}
    {"action":"help"}
    {"action":"stats"}
    {"action":"list_users"}
    {"action":"list_admins"}
    {"action":"list_normal_users"}
    {"action":"new_users_today"}
    {"action":"recent_users","days":7}
    {"action":"get_user","target":"usuario_o_id"}
    {"action":"get_user_field","target":"usuario_o_id","field":"telefono"}
    {"action":"get_random_user"}
    {"action":"get_user_meals","target":"usuario_o_id","date":"today","days":1}
    {"action":"get_user_exercises","target":"usuario_o_id","date":"today"}
    {"action":"get_user_routine","target":"usuario_o_id","date":"today"}
    {"action":"create_user","fields":{"nombre":"Nombre","usuario":"usuario","clave":"clave-segura","correo":"","telefono":"","rol":"user"}}
    {"action":"update_user","target":"usuario_o_id","fields":{"nombre":"nuevo nombre","usuario":"nuevo_usuario","correo":"x@y.com","telefono":"555","clave":"nueva"},"profile":{"sport":"gimnasio","goal":"volumen","weight":72}}
    {"action":"delete_user","target":"usuario_o_id"}
    {"action":"clarify","message":"pregunta corta"}

    Reglas:
    - Si saludan con "hola", "buenas" o similar, usa answer con saludo breve y ofrece ayuda.
    - Si preguntan "cuáles son los perfiles administradores", "admins" o "administradores", usa list_admins.
    - Si preguntan "usuarios normales", "clientes", "usuarios no admin", usa list_normal_users.
    - Si preguntan si hoy se registró alguien, usuarios nuevos hoy, altas de hoy, usa new_users_today.
    - Si preguntan altas recientes, usuarios recientes o nuevos esta semana, usa recent_users con days razonable.
    - Si piden "dame un usuario cualquiera", usa get_random_user.
    - Si preguntan un campo puntual como teléfono, número, correo, nombre o rol de un usuario, usa get_user_field. No uses get_user para eso.
    - Si dicen USUARIO DEMO, usuario demo o usuario_demo, usa target="usuario_demo" si aparece en usuarios.
    - Si dicen "su" y el historial tiene un usuario claro, usa ese mismo target.
    - No inventes usuarios que no aparecen salvo create_user.
    - Para modificar teléfono, correo, nombre, contraseña o usuario usa update_user.fields.
    - Para cambiar datos deportivos/nutricionales usa update_user.profile.
    - Para "ejercicios de hoy" o ejercicios de una fecha usa get_user_exercises; debe devolver los bloques de la rutina guardada, no solo ejercicios marcados como hechos.
    - Para rutina de hoy usa get_user_routine; si no existe, el servidor la preparará.
    - No vuelques JSON completo salvo que el admin pida explícitamente perfil completo.
    - No devuelvas SQL.
    """;
}

static async Task<OpenAiTextResult> CallOpenAiResponse(HttpClient httpClient, IConfiguration configuration, string endpoint, string instructions, string input, int maxTokens, CancellationToken cancellationToken)
{
    var apiKey = configuration["OpenAI:ApiKey"] ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY");
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        throw new InvalidOperationException("Falta configurar OpenAI para la consola admin.");
    }

    var baseUrl = (configuration["OpenAI:BaseUrl"] ?? Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1").TrimEnd('/');
    var model = configuration["OpenAI:Model"] ?? Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-5.4-mini";
    using var message = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses");
    message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    message.Content = new StringContent(JsonSerializer.Serialize(new
    {
        model,
        instructions,
        input,
        max_output_tokens = maxTokens,
        store = false
    }), Encoding.UTF8, "application/json");

    using var response = await httpClient.SendAsync(message, cancellationToken);
    var body = await response.Content.ReadAsStringAsync(cancellationToken);
    if (!response.IsSuccessStatusCode)
    {
        throw new InvalidOperationException(TryExtractApiError(body) ?? $"OpenAI no respondió para {endpoint}.");
    }

    var content = TryExtractAiContent(body) ?? TryExtractResponsesContent(body);
    var clean = SanitizeAiText(content);
    if (string.IsNullOrWhiteSpace(clean))
    {
        throw new InvalidOperationException("La IA respondió vacío.");
    }

    return new OpenAiTextResult(clean, model, EstimateTokens(instructions + "\n" + input), EstimateTokens(clean));
}

static JsonDocument ParseAdminActionJson(string text)
{
    var clean = StringWithoutCodeFence(text);
    var jsonText = MatchJsonObject(clean);
    if (string.IsNullOrWhiteSpace(jsonText))
    {
        throw new InvalidOperationException("La IA no devolvió una acción JSON.");
    }

    return JsonDocument.Parse(jsonText);
}

static async Task<IReadOnlyList<string>> ExecuteAdminAction(JsonElement actionJson, string rawCommand, SessionUser admin, UserStore db, HttpClient httpClient, IConfiguration configuration, CancellationToken cancellationToken)
{
    var action = ReadJsonString(actionJson, "action", "accion")?.Trim().ToLowerInvariant() ?? "help";
    return action switch
    {
        "answer" or "respuesta" or "smalltalk" or "saludo" => [ReadJsonString(actionJson, "message", "mensaje", "text", "texto") ?? "Hola, listo para ayudarte con el panel admin."],
        "help" or "ayuda" => AdminHelpLines(),
        "stats" or "estadisticas" => AdminStatsLines(db.GetStats()),
        "list_users" or "users" or "listar_usuarios" => AdminUserListLines(db.ListUserSummaries(80)),
        "list_admins" or "admins" or "administradores" => AdminUserListLines(db.ListUserSummaries(200).Where(user => string.Equals(user.Rol, "admin", StringComparison.OrdinalIgnoreCase)).ToArray(), "Administradores"),
        "list_normal_users" or "normal_users" or "clientes" or "usuarios_normales" => AdminUserListLines(db.ListUserSummaries(200).Where(user => !string.Equals(user.Rol, "admin", StringComparison.OrdinalIgnoreCase)).ToArray(), "Usuarios normales"),
        "new_users_today" or "usuarios_hoy" or "altas_hoy" => AdminRecentUsersLines(db.ListUserSummaries(200), 1, true),
        "recent_users" or "usuarios_recientes" or "altas_recientes" => AdminRecentUsersLines(db.ListUserSummaries(200), ReadJsonInt(actionJson, 7, "days", "dias"), false),
        "get_user" or "user_info" or "info_usuario" => AdminUserInfoLines(db, ResolveAdminTarget(db, actionJson)),
        "get_user_field" or "campo_usuario" or "user_field" => AdminUserFieldLines(db, ResolveAdminTarget(db, actionJson), ReadJsonString(actionJson, "field", "campo", "dato") ?? ""),
        "get_random_user" or "usuario_cualquiera" or "random_user" => AdminRandomUserLines(db),
        "get_user_meals" or "platillos" or "consultar_platillos" => AdminUserMealsLines(db, ResolveAdminTarget(db, actionJson), ReadDate(actionJson), ReadJsonInt(actionJson, 1, "days", "dias")),
        "get_user_exercises" or "ejercicios" or "rutina_guardada" => await AdminUserExerciseLines(db, ResolveAdminTarget(db, actionJson), ReadDate(actionJson), httpClient, configuration, cancellationToken),
        "get_user_routine" or "routine" or "rutina" => await AdminUserRoutineLines(db, ResolveAdminTarget(db, actionJson), ReadDate(actionJson), httpClient, configuration, cancellationToken),
        "create_user" or "crear_usuario" => AdminCreateUserLines(db, actionJson),
        "update_user" or "modificar_usuario" or "actualizar_usuario" => AdminUpdateUserLines(db, ResolveAdminTarget(db, actionJson), actionJson),
        "delete_user" or "borrar_usuario" or "eliminar_usuario" => AdminDeleteUserLines(db, ResolveAdminTarget(db, actionJson), admin),
        "clarify" or "aclarar" => [ReadJsonString(actionJson, "message", "mensaje") ?? "Necesito que me indiques usuario y acción."],
        _ => [$"Acción no permitida: {action}", "La consola solo ejecuta acciones administrativas conocidas."]
    };
}

static IReadOnlyList<string>? TryAdminShortcut(string rawCommand, UserStore db)
{
    var text = NormalizeConsoleText(rawCommand);
    if (Regex.IsMatch(text, @"^(hola|buenas|hey|que tal|buen dia|buenas tardes|buenas noches)\b"))
    {
        return ["Hola, estoy listo. Puedes pedirme usuarios, admins, altas de hoy, platillos, rutinas o cambios de datos."];
    }

    if ((text.Contains("admin") || text.Contains("administrador")) && (text.Contains("perfil") || text.Contains("usuario") || text.Contains("cu ales") || text.Contains("cuales") || text.Contains("lista")))
    {
        return AdminUserListLines(db.ListUserSummaries(200).Where(user => string.Equals(user.Rol, "admin", StringComparison.OrdinalIgnoreCase)).ToArray(), "Administradores");
    }

    if ((text.Contains("usuarios normales") || text.Contains("usuario normal") || text.Contains("clientes") || text.Contains("no admin") || text.Contains("no administradores")) && !text.Contains("nuevo"))
    {
        return AdminUserListLines(db.ListUserSummaries(200).Where(user => !string.Equals(user.Rol, "admin", StringComparison.OrdinalIgnoreCase)).ToArray(), "Usuarios normales");
    }

    if ((text.Contains("nuevo usuario") || text.Contains("usuarios nuevos") || text.Contains("registro") || text.Contains("registraron") || text.Contains("alta")) && text.Contains("hoy"))
    {
        return AdminRecentUsersLines(db.ListUserSummaries(200), 1, true);
    }

    if ((text.Contains("usuarios recientes") || text.Contains("altas recientes") || text.Contains("nuevos usuarios")) && !text.Contains("hoy"))
    {
        return AdminRecentUsersLines(db.ListUserSummaries(200), 7, false);
    }

    var field = RequestedAdminUserField(text);
    if (!string.IsNullOrWhiteSpace(field))
    {
        var target = ExtractLikelyAdminTarget(text, db);
        if (target is not null)
        {
            return AdminUserFieldLines(db, target, field);
        }
    }

    if ((text.Contains("usuario cualquiera") || text.Contains("usuario aleatorio") || text.Contains("un usuario")) && !text.Contains("crear") && !text.Contains("borra"))
    {
        return AdminRandomUserLines(db);
    }

    return null;
}

static string NormalizeConsoleText(string value)
{
    var lower = value.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
    var sb = new StringBuilder(lower.Length);
    foreach (var c in lower)
    {
        if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
        {
            sb.Append(c);
        }
    }
    return Regex.Replace(sb.ToString(), @"\s+", " ");
}

static string? RequestedAdminUserField(string text)
{
    if (text.Contains("telefono") || text.Contains("telefonico") || text.Contains("celular") || text.Contains("whatsapp"))
    {
        return "telefono";
    }
    if (text.Contains("numero") && (text.Contains("tiene") || text.Contains("de ")))
    {
        return "telefono";
    }
    if (text.Contains("correo") || text.Contains("email") || text.Contains("mail"))
    {
        return "correo";
    }
    if (text.Contains("nombre") && (text.Contains("tiene") || text.Contains("de ")))
    {
        return "nombre";
    }
    if (text.Contains("rol") || text.Contains("permiso") || text.Contains("tipo de usuario"))
    {
        return "rol";
    }
    return null;
}

static DbUser? ExtractLikelyAdminTarget(string text, UserStore db)
{
    var compactText = Regex.Replace(text, @"\s+", "");
    foreach (var summary in db.ListUserSummaries(200).OrderByDescending(user => user.Usuario.Length))
    {
        var compactUser = Regex.Replace(NormalizeConsoleText(summary.Usuario), @"\s+", "");
        var compactName = Regex.Replace(NormalizeConsoleText(summary.Nombre), @"\s+", "");
        if ((!string.IsNullOrWhiteSpace(compactUser) && compactText.Contains(compactUser, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(compactName) && compactText.Contains(compactName, StringComparison.OrdinalIgnoreCase)))
        {
            return db.GetUserById(summary.Id);
        }
    }
    return null;
}

static IReadOnlyList<string> AdminHelpLines() =>
[
    "Consola admin con ChatGPT activa.",
    "Ejemplos:",
    "- dame la rutina de hoy de usuario_demo",
    "- consulta los platillos de usuario_demo de hoy",
    "- cambia el nombre de usuario_demo a usuario_actualizado",
    "- cambia el teléfono de usuario_demo a 555clave-segura567",
    "- crea usuario prueba con contraseña clave-segura",
    "- borra usuario prueba",
    "- lista usuarios",
    "No se ejecuta SQL libre: la IA traduce a acciones permitidas y el servidor valida todo."
];

static IReadOnlyList<string> AdminStatsLines(DbStats stats) =>
[
    $"Usuarios registrados: {stats.TotalUsuarios}",
    $"Administradores: {stats.TotalAdmins}",
    $"Sesiones activas: {stats.SesionesActivas}",
    $"Platillos generados: {stats.PlatillosGenerados}",
    $"Platillos consumidos: {stats.PlatillosConsumidos}",
    $"Rutinas/ejercicios registrados: {stats.RutinasRegistradas}",
    $"Consultas IA registradas: {stats.AiRequests}",
    $"Tokens estimados usados: {stats.TokensEstimados}"
];

static IReadOnlyList<string> AdminUserListLines(IReadOnlyList<AdminUserSummary> users, string title = "Usuarios")
{
    if (users.Count == 0) return [$"{title}: sin registros."];
    return [$"{title}: {users.Count}", .. users.Select(user => $"{user.Id} | {user.Usuario} | {user.Nombre} | {user.Rol} | {user.Correo ?? "-"} | {user.Telefono ?? "-"}")];
}

static IReadOnlyList<string> AdminRecentUsersLines(IReadOnlyList<AdminUserSummary> users, int days, bool onlyToday)
{
    var today = AdminLocalToday();
    var minDate = onlyToday ? today : today.AddDays(-Math.Max(1, days) + 1);
    var filtered = users
        .Where(user =>
        {
            var createdDate = AdminLocalDateFromIso(user.CreatedAt);
            return createdDate.HasValue && (onlyToday ? createdDate.Value == today : createdDate.Value >= minDate && createdDate.Value <= today);
        })
        .OrderByDescending(user => user.CreatedAt)
        .ToArray();
    var title = onlyToday ? $"Usuarios registrados hoy ({today:yyyy-MM-dd})" : $"Usuarios registrados en los últimos {Math.Max(1, days)} días";
    if (filtered.Length == 0)
    {
        return [$"{title}: ninguno."];
    }

    return [$"{title}: {filtered.Length}", .. filtered.Select(user => $"{user.Id} | {user.Usuario} | {user.Nombre} | {user.Rol} | creado {user.CreatedAt}")];
}

static DateTime AdminLocalToday()
{
    return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, AdminTimeZone()).Date;
}

static DateTime? AdminLocalDateFromIso(string value)
{
    if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created))
    {
        return null;
    }

    return TimeZoneInfo.ConvertTime(created, AdminTimeZone()).Date;
}

static TimeZoneInfo AdminTimeZone()
{
    try
    {
        return TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City");
    }
    catch
    {
        return TimeZoneInfo.Local;
    }
}

static string AdminDayLabel(string date)
{
    return DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
        ? parsed.ToString("dddd", new CultureInfo("es-MX"))
        : AdminLocalToday().ToString("dddd", new CultureInfo("es-MX"));
}

static string ProfileSummaryLine(string? profileJson)
{
    if (string.IsNullOrWhiteSpace(profileJson))
    {
        return "sin configurar";
    }

    try
    {
        using var document = JsonDocument.Parse(profileJson);
        var root = document.RootElement;
        var configured = JsonProfileText(root, "configured", "configurado");
        var sport = JsonProfileText(root, "sport", "deporte");
        var goal = JsonProfileText(root, "goal", "objetivo");
        var level = JsonProfileText(root, "level", "nivel");
        var days = JsonProfileText(root, "days", "dias", "días");
        var minutes = JsonProfileText(root, "minutes", "minutos");
        var weight = JsonProfileText(root, "weight", "peso");
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) parts.Add($"configurado={configured}");
        if (!string.IsNullOrWhiteSpace(sport)) parts.Add($"deporte={sport}");
        if (!string.IsNullOrWhiteSpace(goal)) parts.Add($"objetivo={goal}");
        if (!string.IsNullOrWhiteSpace(level)) parts.Add($"nivel={level}");
        if (!string.IsNullOrWhiteSpace(days)) parts.Add($"días={days}");
        if (!string.IsNullOrWhiteSpace(minutes)) parts.Add($"{minutes} min");
        if (!string.IsNullOrWhiteSpace(weight)) parts.Add($"{weight} kg");
        return parts.Count == 0 ? "configurado sin resumen deportivo" : string.Join(", ", parts);
    }
    catch
    {
        return "configurado";
    }
}

static string? JsonProfileText(JsonElement root, params string[] names)
{
    if (root.ValueKind != JsonValueKind.Object)
    {
        return null;
    }

    foreach (var name in names)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            continue;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "sí",
            JsonValueKind.False => "no",
            _ => null
        };
    }
    return null;
}

static AdminWorkoutProfile WorkoutProfileFromJson(string? profileJson)
{
    var sport = "gimnasio";
    var minutes = 45;
    var level = "principiante";
    var goal = "salud";
    if (!string.IsNullOrWhiteSpace(profileJson))
    {
        try
        {
            using var document = JsonDocument.Parse(profileJson);
            sport = JsonProfileText(document.RootElement, "sport", "deporte") ?? sport;
            level = JsonProfileText(document.RootElement, "level", "nivel") ?? level;
            goal = JsonProfileText(document.RootElement, "goal", "objetivo") ?? goal;
            if (int.TryParse(JsonProfileText(document.RootElement, "minutes", "minutos"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMinutes))
            {
                minutes = parsedMinutes;
            }
        }
        catch
        {
        }
    }

    return new AdminWorkoutProfile(sport, Math.Clamp(minutes, 10, 180), level, goal);
}

static AdminWorkoutDayPlan AdminWorkoutDayPlanFromJson(string? profileJson, string date)
{
    var profile = WorkoutProfileFromJson(profileJson);
    var dayLabel = AdminDayLabel(date);
    var selectedDays = AdminTrainingDaysFromJson(profileJson);
    var orderedDays = selectedDays
        .OrderBy(AdminWeekDayIndex)
        .ToArray();
    var normalizedDays = orderedDays
        .Select(NormalizeConsoleText)
        .ToArray();
    var trainingIndex = Array.IndexOf(normalizedDays, NormalizeConsoleText(dayLabel));
    var isTrainingDay = trainingIndex >= 0;
    var focus = AdminWorkoutFocus(profile.Sport, trainingIndex, orderedDays.Length, AdminWorkoutWeekVariant(date));
    return new AdminWorkoutDayPlan(
        dayLabel,
        isTrainingDay,
        isTrainingDay ? "entreno" : "día libre",
        isTrainingDay ? focus.Title : "Movimiento opcional",
        isTrainingDay
            ? $"Hoy toca {focus.Title.ToLowerInvariant()} según la división semanal."
            : "Hoy es día libre según el perfil actual; conviene recuperación activa.",
        trainingIndex,
        orderedDays.Length,
        focus.Title,
        focus.Detail,
        profile);
}

static int AdminWeekDayIndex(string day)
{
    return NormalizeConsoleText(day) switch
    {
        "lunes" => 1,
        "martes" => 2,
        "miercoles" => 3,
        "jueves" => 4,
        "viernes" => 5,
        "sabado" => 6,
        "domingo" => 7,
        _ => 99
    };
}

static int AdminWorkoutWeekVariant(string date)
{
    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
    {
        parsed = AdminLocalToday();
    }
    return ISOWeek.GetWeekOfYear(parsed) % 4;
}

static (string Title, string Detail) AdminWorkoutFocus(string sport, int trainingIndex, int trainingCount, int weekVariant)
{
    if (trainingIndex < 0)
    {
        var recovery = new[]
        {
            ("Recuperación activa", "Movilidad, caminata suave y descarga sin fatigar."),
            ("Movilidad y core suave", "Cadera, columna, hombros y abdomen ligero."),
            ("Cardio regenerativo", "Caminar, pedalear o trotar muy suave."),
            ("Descarga técnica", "Movimientos fáciles para soltar sin acumular carga.")
        };
        return recovery[Math.Abs(weekVariant) % recovery.Length];
    }

    var normalizedSport = NormalizeConsoleText(sport);
    var count = Math.Max(1, trainingCount);
    var index = Math.Max(0, trainingIndex);
    if (normalizedSport.Contains("run"))
    {
        var names = count switch
        {
            1 => new[] { ("Carrera base", "Rodaje cómodo con técnica."), ("Tempo suave", "Ritmo controlado sin llegar al máximo."), ("Cuestas cortas", "Potencia y técnica en subidas breves."), ("Fartlek ligero", "Cambios de ritmo jugando con sensaciones.") },
            2 => new[] { ("Técnica y ritmo", "Bloques cortos con cadencia controlada."), ("Fondo suave", "Distancia cómoda sin apretar.") },
            _ => new[] { ("Rodaje suave", "Base aeróbica y técnica."), ("Intervalos controlados", "Cambios de ritmo con recuperación."), ("Fondo semanal", "Distancia cómoda, sin sprintar."), ("Recuperación activa", "Trote muy suave o movilidad.") }
        };
        return names[(count == 1 ? index + weekVariant : index) % names.Length];
    }
    if (normalizedSport.Contains("cicl"))
    {
        var names = count switch
        {
            1 => new[] { ("Rodaje base", "Cadencia cómoda y técnica."), ("Cadencia alta", "Pedaleo ágil sin mucha carga."), ("Tempo controlado", "Bloques moderados sostenidos."), ("Fuerza en subida", "Baja cadencia controlada.") },
            2 => new[] { ("Cadencia y técnica", "Pedaleo ágil con control."), ("Fondo suave", "Rodaje largo cómodo.") },
            _ => new[] { ("Resistencia base", "Zona cómoda y constante."), ("Cadencia e intervalos", "Bloques cortos de cadencia alta."), ("Fuerza en subida", "Pierna fuerte con baja cadencia controlada."), ("Rodaje regenerativo", "Descarga muy suave.") }
        };
        return names[(count == 1 ? index + weekVariant : index) % names.Length];
    }

    var gym = count switch
    {
        1 => new[] { ("Full body técnico", "Todo el cuerpo con volumen moderado."), ("Full body fuerza", "Basicos con descansos amplios."), ("Full body hipertrofia", "Más repeticiones y bombeo controlado."), ("Circuito fuerza-cardio", "Fuerza ligera con acondicionamiento.") },
        2 => new[] { ("Torso", "Pecho, espalda, hombro y brazos."), ("Pierna y core", "Pierna, glúteo y abdomen.") },
        3 => new[] { ("Empuje de torso", "Pecho, hombro y tríceps."), ("Pierna y core", "Pierna, glúteo y abdomen."), ("Tirón y cardio", "Espalda, bíceps y cardio corto.") },
        4 => new[] { ("Empuje", "Pecho, hombro y tríceps."), ("Tirón", "Espalda y bíceps."), ("Pierna", "Pierna y glúteo."), ("Cardio y core", "Condición y abdomen.") },
        _ => new[] { ("Empuje", "Pecho, hombro y tríceps."), ("Tirón", "Espalda y bíceps."), ("Pierna", "Pierna y glúteo."), ("Cardio y core", "Condición y abdomen."), ("Full body ligero", "Técnica y bombeo sin agotar.") }
    };
    return gym[(count == 1 ? index + weekVariant : index) % gym.Length];
}

static IReadOnlyList<string> AdminTrainingDaysFromJson(string? profileJson)
{
    if (string.IsNullOrWhiteSpace(profileJson))
    {
        return ["lunes", "miércoles", "viernes"];
    }

    try
    {
        using var document = JsonDocument.Parse(profileJson);
        var days = JsonProfileText(document.RootElement, "days", "dias", "días");
        return string.IsNullOrWhiteSpace(days)
            ? ["lunes", "miércoles", "viernes"]
            : days.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
    catch
    {
        return ["lunes", "miércoles", "viernes"];
    }
}

static IReadOnlyList<string> AdminUserInfoLines(UserStore db, DbUser user)
{
    var profile = db.GetProfileJson(user.Id);
    return [
        $"Usuario: {user.Usuario} (id {user.Id})",
        $"Nombre: {user.Nombre}",
        $"Rol: {user.Rol}",
        $"Correo: {user.Correo ?? "-"}",
        $"Teléfono: {user.Telefono ?? "-"}",
        $"Perfil: {ProfileSummaryLine(profile)}"
    ];
}

static IReadOnlyList<string> AdminRandomUserLines(UserStore db)
{
    var users = db.ListUserSummaries(200)
        .Where(user => !string.Equals(user.Rol, "admin", StringComparison.OrdinalIgnoreCase))
        .ToArray();
    if (users.Length == 0)
    {
        users = db.ListUserSummaries(200).ToArray();
    }
    if (users.Length == 0)
    {
        return ["No hay usuarios registrados."];
    }

    var user = users[RandomNumberGenerator.GetInt32(users.Length)];
    return [
        $"Usuario: {user.Usuario} (id {user.Id})",
        $"Nombre: {user.Nombre}",
        $"Rol: {user.Rol}",
        $"Correo: {user.Correo ?? "-"}",
        $"Teléfono: {user.Telefono ?? "-"}"
    ];
}

static IReadOnlyList<string> AdminUserFieldLines(UserStore db, DbUser user, string field)
{
    var normalized = NormalizeConsoleText(field);
    if (normalized.Contains("telefono") || normalized.Contains("telefonico") || normalized.Contains("celular") || normalized.Contains("numero") || normalized.Contains("whatsapp"))
    {
        return [$"Teléfono de {user.Usuario}: {(!string.IsNullOrWhiteSpace(user.Telefono) ? user.Telefono : "sin número registrado")}"];
    }
    if (normalized.Contains("correo") || normalized.Contains("email") || normalized.Contains("mail"))
    {
        return [$"Correo de {user.Usuario}: {(!string.IsNullOrWhiteSpace(user.Correo) ? user.Correo : "sin correo registrado")}"];
    }
    if (normalized.Contains("nombre"))
    {
        return [$"Nombre de {user.Usuario}: {user.Nombre}"];
    }
    if (normalized.Contains("rol") || normalized.Contains("tipo") || normalized.Contains("permiso"))
    {
        return [$"Rol de {user.Usuario}: {user.Rol}"];
    }
    if (normalized.Contains("perfil"))
    {
        return [$"Perfil de {user.Usuario}: {ProfileSummaryLine(db.GetProfileJson(user.Id))}"];
    }

    return AdminUserInfoLines(db, user);
}

static IReadOnlyList<string> AdminUserMealsLines(UserStore db, DbUser user, string date, int days)
{
    var generated = db.GetGeneratedMeals(user.Id, date, Math.Clamp(days, 1, 30));
    var consumed = db.GetMealLogs(user.Id, date).Where(item => item.Consumed).ToArray();
    var lines = new List<string> { $"Platillos de {user.Usuario} hasta {date} ({Math.Clamp(days, 1, 30)} día/s):" };
    if (!generated.Any()) lines.Add("Sin platillos generados.");
    lines.AddRange(generated.Select(item => $"- {item.Date} {item.Label}: {item.Name} ({item.Kcal} kcal, {item.Protein}P/{item.Carbs}C/{item.Fat}G)"));
    lines.Add(consumed.Length == 0 ? "Consumidos hoy: ninguno." : "Consumidos hoy: " + string.Join(", ", consumed.Select(item => $"{item.Label}: {item.Name}")));
    return lines;
}

static async Task<IReadOnlyList<string>> AdminUserExerciseLines(UserStore db, DbUser user, string date, HttpClient httpClient, IConfiguration configuration, CancellationToken cancellationToken)
{
    var workout = db.GetGeneratedWorkouts(user.Id, date, 1).FirstOrDefault(item => item.Date == date && !string.IsNullOrWhiteSpace(item.RoutineText));
    if (workout is null)
    {
        _ = await AdminUserRoutineLines(db, user, date, httpClient, configuration, cancellationToken);
        workout = db.GetGeneratedWorkouts(user.Id, date, 1).FirstOrDefault(item => item.Date == date && !string.IsNullOrWhiteSpace(item.RoutineText));
    }

    if (workout is null)
    {
        return [$"No encontré rutina para {user.Usuario} ({date})."];
    }

    var exerciseLines = WorkoutItemLinesFromJson(workout.ItemsJson);
    if (exerciseLines.Count == 0)
    {
        exerciseLines = WorkoutExerciseLinesFromRoutineText(workout.RoutineText);
    }

    if (exerciseLines.Count == 0)
    {
        return [$"Ejercicios de {user.Usuario} ({date}):", workout.RoutineText];
    }

    return [$"Ejercicios de {user.Usuario} ({date}) - {workout.Title}:", .. exerciseLines];
}

static List<string> WorkoutItemLinesFromJson(string? itemsJson)
{
    var lines = new List<string>();
    if (string.IsNullOrWhiteSpace(itemsJson)) return lines;

    try
    {
        using var document = JsonDocument.Parse(itemsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return lines;

        var index = 1;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var title = ReadJsonString(item, "title", "titulo") ?? "Ejercicio";
            var type = ReadJsonString(item, "type", "tipo") ?? "Ejercicio";
            var detail = ReadJsonString(item, "detail", "detalle") ?? "Bloque de rutina.";
            var metric = ReadJsonString(item, "metric", "metrica") ?? "";
            var start = ReadJsonString(item, "start", "inicio") ?? "";
            var end = ReadJsonString(item, "end", "fin") ?? "";
            var schedule = string.IsNullOrWhiteSpace(start) && string.IsNullOrWhiteSpace(end) ? "" : $" | {start}-{end}";
            var metricText = string.IsNullOrWhiteSpace(metric) ? "" : $" | {metric}";
            lines.Add($"- {index}. {title} ({type}){metricText}{schedule}: {detail}");
            index++;
        }
    }
    catch
    {
        return [];
    }

    return lines;
}

static List<string> WorkoutExerciseLinesFromRoutineText(string routineText)
{
    var lines = new List<string>();
    if (string.IsNullOrWhiteSpace(routineText)) return lines;

    var current = new StringBuilder();
    void Flush()
    {
        if (current.Length == 0) return;
        var text = Regex.Replace(current.ToString(), "\\s+", " ").Trim();
        if (text.Length > 320) text = text[..320].TrimEnd() + "...";
        lines.Add("- " + text);
        current.Clear();
    }

    foreach (var rawLine in routineText.Replace("\r", "").Split('\n'))
    {
        var clean = rawLine.Trim();
        if (string.IsNullOrWhiteSpace(clean)) continue;
        if (Regex.IsMatch(clean, "^\\d+\\.\\s+"))
        {
            Flush();
            current.Append(Regex.Replace(clean, "^\\d+\\.\\s+", ""));
            continue;
        }

        if (current.Length > 0 && !clean.StartsWith("Nota:", StringComparison.OrdinalIgnoreCase))
        {
            current.Append(' ').Append(clean);
        }
    }

    Flush();
    return lines.Take(12).ToList();
}

static async Task<IReadOnlyList<string>> AdminUserRoutineLines(UserStore db, DbUser user, string date, HttpClient httpClient, IConfiguration configuration, CancellationToken cancellationToken)
{
    var profileJson = db.GetProfileJson(user.Id) ?? "{}";
    var workoutPlan = AdminWorkoutDayPlanFromJson(profileJson, date);
    var saved = db.GetGeneratedWorkouts(user.Id, date, 1).FirstOrDefault(item => item.Date == date && !string.IsNullOrWhiteSpace(item.RoutineText));
    if (saved is not null && string.Equals(saved.Mode, workoutPlan.Mode, StringComparison.OrdinalIgnoreCase))
    {
        return [$"Rutina para {user.Usuario} ({date}):", saved.RoutineText];
    }

    var meals = db.GetGeneratedMeals(user.Id, date, 7).Take(12).ToArray();
    var exercises = db.GetExerciseLogs(user.Id, date, 14).Where(item => item.Done).Take(12).ToArray();
    var prompt = BuildAdminRoutinePrompt(user, profileJson, workoutPlan, meals, exercises, date);
    try
    {
        var result = await CallOpenAiResponse(
            httpClient,
            configuration,
            "admin-user-routine",
            "Eres asistente de consola admin de una app fitness. Responde en español, claro y accionable. No menciones APIs, proveedores, base de datos ni que estás guardando información.",
            prompt,
            2200,
            cancellationToken);
        db.SaveAiUsage(new AiUsageLog("openai", "/api/admin/routine", result.Model, result.InputTokens, result.OutputTokens, true));

        db.SaveGeneratedWorkout(user.Id, new GeneratedWorkoutRequest(
            date,
            workoutPlan.Title,
            workoutPlan.Intro,
            workoutPlan.Profile.Sport,
            workoutPlan.DayLabel,
            workoutPlan.Mode,
            workoutPlan.Profile.Minutes,
            result.Text,
            null));

        return [$"Rutina para {user.Usuario} ({date}):", result.Text];
    }
    catch
    {
        return [
            "No pude preparar la rutina ahora mismo.",
            "Intenta de nuevo en unos segundos."
        ];
    }
}

static string BuildAdminRoutinePrompt(DbUser user, string profileJson, AdminWorkoutDayPlan workoutPlan, IReadOnlyList<GeneratedMealEntry> meals, IReadOnlyList<ExerciseLogEntry> exercises, string date)
{
    var mealText = meals.Count == 0 ? "Sin platillos generados recientes." : string.Join("\n", meals.Select(item => $"- {item.Date} {item.Label}: {item.Name} ({item.Kcal} kcal)"));
    var exerciseText = exercises.Count == 0 ? "Sin ejercicios completados recientes." : string.Join("\n", exercises.Select(item => $"- {item.Date}: {item.Title}, {item.DurationMinutes} min, {item.Calories} kcal"));
    return $"""
    Usuario: {user.Usuario}
    Nombre: {user.Nombre}
    Fecha solicitada: {date}
    Dia solicitado: {workoutPlan.DayLabel}
    Estado del dia: {(workoutPlan.IsTrainingDay ? "si toca entrenamiento" : "no toca entrenamiento; debe ser dia libre/recuperacion activa")}
    Deporte: {workoutPlan.Profile.Sport}
    Objetivo: {workoutPlan.Profile.Goal}
    Nivel: {workoutPlan.Profile.Level}
    Minutos: {workoutPlan.Profile.Minutes}
    Division semanal: dia {(workoutPlan.TrainingIndex >= 0 ? workoutPlan.TrainingIndex + 1 : 0)} de {Math.Max(1, workoutPlan.TrainingCount)}
    Enfoque de hoy: {workoutPlan.FocusTitle}
    Detalle del enfoque: {workoutPlan.FocusDetail}
    Perfil JSON:
    {profileJson}

    Platillos recientes:
    {mealText}

    Ejercicios completados recientes:
    {exerciseText}

    Prepara la rutina final de la fecha solicitada.
    Formato:
    Rutina: titulo corto
    Horario recomendado: hora o ventana sugerida
    Calentamiento: 2 a 4 puntos
    Bloque principal: ejercicios con series/reps/tiempos y descansos
    Cierre: movilidad o respiracion
    Nota: si hoy debe ser descanso activo, dilo con una alternativa suave

    Reglas:
    - Si "Estado del dia" dice que no toca entrenamiento, NO mandes rutina pesada: manda movimiento opcional, movilidad, caminata suave, core ligero o recuperacion activa.
    - Si si toca entrenamiento, manda una rutina completa para el deporte y objetivo.
    - Respeta el enfoque semanal de hoy; no conviertas todos los dias en full body.
    - No repitas pierna todos los dias. Alterna empuje, tiron, pierna, cardio/core o el equivalente del deporte.
    - No digas que la estas generando.
    - No digas que la estas guardando.
    - No menciones bases de datos ni proveedores.
    - Ajusta volumen e intensidad al perfil.
    """;
}

static IReadOnlyList<string> AdminCreateUserLines(UserStore db, JsonElement actionJson)
{
    var fields = ReadJsonObject(actionJson, "fields", "datos", "data") ?? actionJson;
    var usuario = ReadJsonString(fields, "usuario", "user", "username") ?? ReadJsonString(actionJson, "target");
    var clave = ReadJsonString(fields, "clave", "password", "contraseña");
    var nombre = ReadJsonString(fields, "nombre", "name") ?? usuario;
    var correo = ReadJsonString(fields, "correo", "email");
    var telefono = ReadJsonString(fields, "telefono", "phone", "numero", "número");
    var rol = NormalizeRole(ReadJsonString(fields, "rol", "role") ?? "user");
    if (string.IsNullOrWhiteSpace(usuario))
    {
        return ["Falta el usuario."];
    }
    if (string.IsNullOrWhiteSpace(clave) || clave.Length < 8)
    {
        return ["La contraseña es obligatoria y debe tener al menos 8 caracteres."];
    }

    var created = db.CreateUser(nombre ?? usuario, usuario, clave, rol, correo, telefono);
    return created is null
        ? [$"No se creó: el usuario {usuario} ya existe."]
        : [$"Usuario creado: {created.Usuario} (id {created.Id}, rol {created.Rol})."];
}

static IReadOnlyList<string> AdminUpdateUserLines(UserStore db, DbUser user, JsonElement actionJson)
{
    var fields = ReadJsonObject(actionJson, "fields", "datos", "data", "cambios") ?? actionJson;
    var profileFields = ReadJsonObject(actionJson, "profile", "perfil", "profileFields");
    var nombre = ReadJsonString(fields, "nombre", "name", "nuevoNombre") ?? user.Nombre;
    var usuario = ReadJsonString(fields, "usuario", "username", "user", "nuevoUsuario") ?? user.Usuario;
    var correo = ReadJsonString(fields, "correo", "email") ?? user.Correo;
    var telefono = ReadJsonString(fields, "telefono", "phone", "numero", "número") ?? user.Telefono;
    var clave = ReadJsonString(fields, "clave", "password", "contraseña");
    var roleValue = ReadJsonString(fields, "rol", "role");
    var profileJson = MergeProfileJson(db.GetProfileJson(user.Id), fields, profileFields);

    var updated = db.UpdateUserAndProfile(user.Id, nombre, usuario, correo, telefono, clave, profileJson);
    if (updated is null)
    {
        return ["No se pudo actualizar: usuario duplicado o datos inválidos."];
    }

    if (!string.IsNullOrWhiteSpace(roleValue))
    {
        updated = db.UpdateUserRole(updated.Id, NormalizeRole(roleValue)) ?? updated;
    }

    return [
        $"Usuario actualizado: {updated.Usuario} (id {updated.Id}).",
        $"Nombre: {updated.Nombre}",
        $"Correo: {updated.Correo ?? "-"}",
        $"Teléfono: {updated.Telefono ?? "-"}",
        "Perfil actualizado si se enviaron campos deportivos/nutricionales."
    ];
}

static IReadOnlyList<string> AdminDeleteUserLines(UserStore db, DbUser user, SessionUser admin)
{
    if (user.Id == admin.Id)
    {
        return ["No puedes borrar la cuenta admin con la que estás conectado."];
    }
    if (string.Equals(user.Rol, "admin", StringComparison.OrdinalIgnoreCase))
    {
        return ["Por seguridad no borro otros administradores desde la consola asistida."];
    }

    return db.DeleteUser(user.Id)
        ? [$"Usuario borrado: {user.Usuario} (id {user.Id})."]
        : [$"No se borró {user.Usuario}. Puede que sea admin o ya no exista."];
}

static DbUser ResolveAdminTarget(UserStore db, JsonElement actionJson)
{
    var target = ReadJsonString(actionJson, "target", "usuario", "user", "username", "id");
    var userId = ReadJsonLong(actionJson, "userId", "user_id");
    var user = userId.HasValue ? db.GetUserById(userId.Value) : null;
    user ??= string.IsNullOrWhiteSpace(target) ? null : db.FindUserForAdmin(target);
    return user ?? throw new InvalidOperationException($"No encontré el usuario solicitado: {target ?? "sin target"}.");
}

static string MergeProfileJson(string? currentProfileJson, JsonElement fields, JsonElement? explicitProfile)
{
    JsonObject profile;
    try
    {
        profile = JsonNode.Parse(string.IsNullOrWhiteSpace(currentProfileJson) ? "{}" : currentProfileJson) as JsonObject ?? new JsonObject();
    }
    catch
    {
        profile = new JsonObject();
    }

    if (!profile.ContainsKey("configured")) profile["configured"] = true;
    ApplyProfileFields(profile, fields);
    if (explicitProfile.HasValue) ApplyProfileFields(profile, explicitProfile.Value);
    return profile.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
}

static void ApplyProfileFields(JsonObject profile, JsonElement source)
{
    if (source.ValueKind != JsonValueKind.Object) return;
    foreach (var property in source.EnumerateObject())
    {
        var key = NormalizeProfileAdminKey(property.Name);
        if (key is null) continue;
        profile[key] = JsonNode.Parse(property.Value.GetRawText());
    }
}

static string? NormalizeProfileAdminKey(string key)
{
    var normalized = key.Trim().ToLowerInvariant();
    return normalized switch
    {
        "configured" or "configurado" => "configured",
        "avatar" => "avatar",
        "sport" or "deporte" => "sport",
        "place" or "lugar" => "place",
        "equipment" or "equipo" => "equipment",
        "weight" or "peso" => "weight",
        "frequency" or "frecuencia" or "diasporsemana" => "frequency",
        "days" or "dias" or "días" => "days",
        "rantoday" or "entrenohoy" or "corriohoy" => "ranToday",
        "kmtoday" or "kmhoy" or "kilometroshoy" => "kmToday",
        "preference" or "preferencia" => "preference",
        "breakfastdone" or "desayuno" or "yadesayuno" => "breakfastDone",
        "lunchdone" or "comida" or "yacomio" => "lunchDone",
        "minutes" or "minutos" => "minutes",
        "age" or "edad" => "age",
        "level" or "nivel" => "level",
        "diet" or "dieta" => "diet",
        "injury" or "lesion" or "lesión" => "injury",
        "goal" or "objetivo" => "goal",
        _ => null
    };
}

static string NormalizeRole(string value)
{
    return string.Equals(value, "admin", StringComparison.OrdinalIgnoreCase) ? "admin" : "user";
}

static string ReadDate(JsonElement actionJson)
{
    var value = ReadJsonString(actionJson, "date", "fecha");
    if (string.IsNullOrWhiteSpace(value) || value.Equals("today", StringComparison.OrdinalIgnoreCase) || value.Equals("hoy", StringComparison.OrdinalIgnoreCase))
    {
        return AdminLocalToday().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
    return DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
        ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : AdminLocalToday().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

static JsonElement? ReadJsonObject(JsonElement element, params string[] names)
{
    foreach (var name in names)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object)
        {
            return value;
        }
    }
    return null;
}

static string? ReadJsonString(JsonElement element, params string[] names)
{
    foreach (var name in names)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) continue;
        if (value.ValueKind == JsonValueKind.String) return value.GetString();
        if (value.ValueKind == JsonValueKind.Number || value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) return value.ToString();
    }
    return null;
}

static int ReadJsonInt(JsonElement element, int fallback, params string[] names)
{
    var text = ReadJsonString(element, names);
    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;
}

static long? ReadJsonLong(JsonElement element, params string[] names)
{
    var text = ReadJsonString(element, names);
    return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
}

static string StringWithoutCodeFence(string text)
{
    return Regex.Replace(text.Trim(), "^```(?:json)?|```$", "", RegexOptions.IgnoreCase).Trim();
}

static string MatchJsonObject(string text)
{
    return Regex.Match(text, "\\{[\\s\\S]*\\}").Value;
}

static int ReadPositiveInt(string? value, int fallback)
{
    return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
        ? parsed
        : fallback;
}

static int EstimateTokens(string? text)
{
    if (string.IsNullOrWhiteSpace(text))
    {
        return 0;
    }

    return Math.Max(1, (int)Math.Ceiling(text.Length / 4.0));
}

static string? SanitizeAiText(string? content)
{
    if (string.IsNullOrWhiteSpace(content))
    {
        return null;
    }

    var json = ExtractJsonCandidate(content);
    if (!string.IsNullOrWhiteSpace(json))
    {
        return json;
    }

    var clean = Regex.Replace(content, "<think>.*?</think>", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase).Trim();
    clean = Regex.Replace(clean, "^<think>.*", string.Empty, RegexOptions.Singleline | RegexOptions.IgnoreCase).Trim();
    clean = clean.Replace("**", string.Empty);
    return string.IsNullOrWhiteSpace(clean) ? null : clean;
}

static string? ExtractJsonCandidate(string content)
{
    string? candidate = null;
    for (var i = 0; i < content.Length; i++)
    {
        if (content[i] is not ('{' or '['))
        {
            continue;
        }

        var open = content[i];
        var close = open == '{' ? '}' : ']';
        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var j = i; j < content.Length; j++)
        {
            var ch = content[j];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == open)
            {
                depth++;
            }
            else if (ch == close)
            {
                depth--;
                if (depth == 0)
                {
                    var text = content[i..(j + 1)].Trim();
                    if (text.Contains("\"key\"", StringComparison.OrdinalIgnoreCase) && text.Contains("\"kcal\"", StringComparison.OrdinalIgnoreCase))
                    {
                        candidate = text;
                    }
                    break;
                }
            }
        }
    }

    return candidate;
}

static string? TryExtractAiContent(string body)
{
    if (string.IsNullOrWhiteSpace(body))
    {
        return null;
    }

    using var doc = JsonDocument.Parse(body);
    if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
    {
        return null;
    }

    var first = choices[0];
    if (first.TryGetProperty("message", out var message) &&
        message.TryGetProperty("content", out var messageContent) &&
        messageContent.ValueKind == JsonValueKind.String)
    {
        return messageContent.GetString();
    }

    if (first.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
    {
        return text.GetString();
    }

    if (first.TryGetProperty("delta", out var delta) &&
        delta.TryGetProperty("content", out var deltaContent) &&
        deltaContent.ValueKind == JsonValueKind.String)
    {
        return deltaContent.GetString();
    }

    return null;
}

static string? TryExtractResponsesContent(string body)
{
    if (string.IsNullOrWhiteSpace(body))
    {
        return null;
    }

    using var doc = JsonDocument.Parse(body);
    if (doc.RootElement.TryGetProperty("output_text", out var outputText) && outputText.ValueKind == JsonValueKind.String)
    {
        return outputText.GetString();
    }

    if (!doc.RootElement.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
    {
        return null;
    }

    var parts = new List<string>();
    foreach (var item in output.EnumerateArray())
    {
        if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            continue;
        }

        foreach (var contentItem in content.EnumerateArray())
        {
            if (contentItem.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                var value = text.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    parts.Add(value);
                }
            }
        }
    }

    return parts.Count == 0 ? null : string.Join("\n", parts);
}

static string? TryExtractApiError(string body)
{
    if (string.IsNullOrWhiteSpace(body))
    {
        return null;
    }

    try
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            var code = error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String
                ? codeElement.GetString()
                : string.Empty;
            if (string.Equals(code, "insufficient_quota", StringComparison.OrdinalIgnoreCase))
            {
                return "OpenAI no tiene cuota disponible para recetas. Revisa creditos/billing de esa API key o usa otra clave.";
            }

            if (error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String)
            {
                return messageElement.GetString();
            }
        }

        if (root.TryGetProperty("message", out var directMessage) && directMessage.ValueKind == JsonValueKind.String)
        {
            return directMessage.GetString();
        }
    }
    catch
    {
        return null;
    }

    return null;
}

internal sealed record RegisterRequest(string Nombre, string Usuario, string Clave, string? Correo, string? Telefono);
internal sealed record LoginRequest(string Usuario, string Clave);
internal sealed record AuthResponse(bool Autenticado, string Token, string Nombre, string Usuario, string Rol, string? Correo, string? Telefono);
internal sealed record ProfileUpdateRequest(string Nombre, string Usuario, string? Correo, string? Telefono, string? Clave, JsonElement Perfil);
internal sealed record ProfileResponse(string Nombre, string Usuario, string Rol, string? Correo, string? Telefono, string? PerfilJson);
internal sealed record ProfileSaveResponse(bool Guardado, string Token, string Nombre, string Usuario, string Rol, string? Correo, string? Telefono, string? PerfilJson);
internal sealed record MealLogRequest(string Date, string MealKey, string Label, string Name, int Kcal, int Protein, int Carbs, int Fat, bool Consumed, string? Recipe);
internal sealed record MealLogEntry(string Date, string MealKey, string Label, string Name, int Kcal, int Protein, int Carbs, int Fat, bool Consumed, string? Recipe);
internal sealed record GeneratedMealRequest(string Date, string MealKey, string Label, string Name, string Detail, int Kcal, int Protein, int Carbs, int Fat, string? Recipe, string? Tag, string? ShoppingList);
internal sealed record GeneratedMealEntry(string Date, string MealKey, string Label, string Name, string Detail, int Kcal, int Protein, int Carbs, int Fat, string? Recipe, string? Tag, string? ShoppingList);
internal sealed record ExerciseLogRequest(string Date, string ExerciseKey, string? Source, string Sport, string Title, string Detail, string? Metric, bool Done, int Calories, decimal Kilometers, decimal MuscleScore, int DurationMinutes, string? Summary);
internal sealed record ExerciseLogEntry(string Date, string ExerciseKey, string? Source, string Sport, string Title, string Detail, string? Metric, bool Done, int Calories, decimal Kilometers, decimal MuscleScore, int DurationMinutes, string? Summary);
internal sealed record GeneratedWorkoutRequest(string Date, string Title, string Intro, string SportLabel, string DayLabel, string Mode, int Minutes, string RoutineText, string? ItemsJson);
internal sealed record GeneratedWorkoutEntry(string Date, string Title, string Intro, string SportLabel, string DayLabel, string Mode, int Minutes, string RoutineText, string? ItemsJson);
internal sealed record GeneratedRecipeRequest(string Date, string? MealKey, string? MealLabel, string Title, string Text, string? Source);
internal sealed record GeneratedRecipeEntry(long Id, string Date, string? MealKey, string? MealLabel, string Title, string Text, string? Source, string CreatedAt);
internal sealed record AppStateSaveRequest(string Key, JsonElement Value);
internal sealed record AppStateEntry(string Key, string Json);
internal sealed record StreakDay(string Date, string DayLabel, int Generated, int Consumed, int Percent, int Kcal, int Protein, bool Perfect);
internal sealed record AchievementEntry(string Key, string Title, string Detail, string EarnedAt);
internal sealed record StreakResponse(int CurrentStreak, int BestStreak, int PerfectDays, int TotalConsumedMeals, IReadOnlyList<StreakDay> BestDays, IReadOnlyList<StreakDay> RecentDays, IReadOnlyList<AchievementEntry> Achievements, string Message);
internal sealed record SessionUser(long Id, string Nombre, string Usuario, string Rol, string? Correo, string? Telefono);
internal sealed record DbUser(long Id, string Nombre, string Usuario, string Rol, string? Correo, string? Telefono);
internal sealed record AdminUserSummary(long Id, string Nombre, string Usuario, string Rol, string? Correo, string? Telefono, string CreatedAt);
internal sealed record DbStats(int TotalUsuarios, int TotalAdmins, int SesionesActivas, int PlatillosGenerados, int PlatillosConsumidos, int RutinasRegistradas, int AiRequests, int TokensEstimados);
internal sealed record AiUsageLog(string Provider, string Endpoint, string Model, int InputTokens, int OutputTokens, bool Success);
internal sealed record OpenAiTextResult(string Text, string Model, int InputTokens, int OutputTokens);
internal sealed record AdminWorkoutProfile(string Sport, int Minutes, string Level, string Goal);
internal sealed record AdminWorkoutDayPlan(string DayLabel, bool IsTrainingDay, string Mode, string Title, string Intro, int TrainingIndex, int TrainingCount, string FocusTitle, string FocusDetail, AdminWorkoutProfile Profile);
internal sealed record AdminConsole(IReadOnlyList<string> Lineas, int UsuariosDemo, int Reglas, int RecomendacionesDemo, int UsuariosRegistrados, int Admins, int SesionesActivas, int PlatillosGenerados, int PlatillosConsumidos, int RutinasRegistradas, int AiRequests, int TokensEstimados, IReadOnlyList<AdminUserSummary> Usuarios);
internal sealed record AdminCommandRequest(string Command, IReadOnlyList<string>? History = null);
internal sealed record AdminCommandResponse(IReadOnlyList<string> Lineas);
internal sealed record AiPlanRequest(PerfilUsuario Usuario, IReadOnlyList<string> Recomendaciones, bool Compacto = false);
internal sealed record AiPlanResponse(bool Activa, string Texto, string Estado);

internal sealed class UserStore
{
    private const string DefaultConnectionString = "Server=127.0.0.1;Port=3307;Database=sistema_experto;User ID=root;Password=;SslMode=Disabled;Connection Timeout=10;Default Command Timeout=30;Allow User Variables=True;";
    private readonly string _connectionString;
    private readonly string _database;

    public UserStore(IConfiguration configuration)
    {
        var configured = configuration["MariaDb:ConnectionString"]
            ?? Environment.GetEnvironmentVariable("MARIADB_CONNECTION")
            ?? DefaultConnectionString;

        var builder = new MySqlConnectionStringBuilder(configured);
        if (string.IsNullOrWhiteSpace(builder.Database))
        {
            builder.Database = "sistema_experto";
        }

        _database = builder.Database;
        _connectionString = builder.ConnectionString;
    }

    public void Initialize()
    {
        EnsureDatabase();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS users (
                id BIGINT NOT NULL AUTO_INCREMENT,
                nombre VARCHAR(160) NOT NULL,
                usuario VARCHAR(120) NOT NULL,
                correo VARCHAR(180) NULL,
                telefono VARCHAR(40) NULL,
                password_hash VARCHAR(128) NOT NULL,
                salt VARCHAR(64) NOT NULL,
                rol VARCHAR(40) NOT NULL,
                created_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (id),
                UNIQUE KEY uq_users_usuario (usuario)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = "ALTER TABLE users ADD COLUMN IF NOT EXISTS correo VARCHAR(180) NULL;";
        command.ExecuteNonQuery();
        command.CommandText = "ALTER TABLE users ADD COLUMN IF NOT EXISTS telefono VARCHAR(40) NULL;";
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS auth_sessions (
                token VARCHAR(128) NOT NULL,
                user_id BIGINT NOT NULL,
                created_at VARCHAR(40) NOT NULL,
                last_seen_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (token),
                KEY ix_auth_sessions_user (user_id),
                CONSTRAINT fk_auth_sessions_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS user_profiles (
                user_id BIGINT NOT NULL,
                profile_json LONGTEXT NOT NULL,
                updated_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (user_id),
                CONSTRAINT fk_user_profiles_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS user_app_state (
                user_id BIGINT NOT NULL,
                state_key VARCHAR(80) NOT NULL,
                state_json LONGTEXT NOT NULL,
                updated_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (user_id, state_key),
                KEY ix_user_app_state_user (user_id),
                CONSTRAINT fk_user_app_state_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS meal_logs (
                user_id BIGINT NOT NULL,
                meal_date DATE NOT NULL,
                meal_key VARCHAR(40) NOT NULL,
                label VARCHAR(80) NOT NULL,
                name VARCHAR(220) NOT NULL,
                kcal INT NOT NULL,
                protein INT NOT NULL,
                carbs INT NOT NULL,
                fat INT NOT NULL,
                consumed TINYINT(1) NOT NULL,
                recipe LONGTEXT NULL,
                updated_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (user_id, meal_date, meal_key),
                CONSTRAINT fk_meal_logs_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS generated_meals (
                user_id BIGINT NOT NULL,
                meal_date DATE NOT NULL,
                meal_key VARCHAR(40) NOT NULL,
                label VARCHAR(80) NOT NULL,
                name VARCHAR(220) NOT NULL,
                detail VARCHAR(360) NOT NULL,
                kcal INT NOT NULL,
                protein INT NOT NULL,
                carbs INT NOT NULL,
                fat INT NOT NULL,
                tag VARCHAR(80) NULL,
                recipe LONGTEXT NULL,
                shopping_list LONGTEXT NULL,
                updated_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (user_id, meal_date, meal_key),
                KEY ix_generated_meals_user_date (user_id, meal_date),
                CONSTRAINT fk_generated_meals_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = "ALTER TABLE generated_meals ADD COLUMN IF NOT EXISTS shopping_list LONGTEXT NULL;";
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS generated_recipes (
                id BIGINT NOT NULL AUTO_INCREMENT,
                user_id BIGINT NOT NULL,
                recipe_date DATE NOT NULL,
                meal_key VARCHAR(40) NULL,
                meal_label VARCHAR(80) NULL,
                title VARCHAR(220) NOT NULL,
                recipe_text LONGTEXT NOT NULL,
                source VARCHAR(80) NULL,
                created_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (id),
                KEY ix_generated_recipes_user_date (user_id, recipe_date),
                CONSTRAINT fk_generated_recipes_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS user_achievements (
                user_id BIGINT NOT NULL,
                achievement_key VARCHAR(80) NOT NULL,
                title VARCHAR(160) NOT NULL,
                detail VARCHAR(360) NOT NULL,
                earned_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (user_id, achievement_key),
                KEY ix_user_achievements_user (user_id),
                CONSTRAINT fk_user_achievements_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS exercise_logs (
                user_id BIGINT NOT NULL,
                exercise_date DATE NOT NULL,
                exercise_key VARCHAR(120) NOT NULL,
                source VARCHAR(40) NULL,
                sport VARCHAR(40) NOT NULL,
                title VARCHAR(180) NOT NULL,
                detail VARCHAR(600) NOT NULL,
                metric VARCHAR(80) NULL,
                done TINYINT(1) NOT NULL,
                calories INT NOT NULL,
                kilometers DECIMAL(8,2) NOT NULL,
                muscle_score DECIMAL(8,2) NOT NULL,
                duration_minutes INT NOT NULL,
                summary VARCHAR(360) NULL,
                updated_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (user_id, exercise_date, exercise_key),
                KEY ix_exercise_logs_user_date (user_id, exercise_date),
                CONSTRAINT fk_exercise_logs_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS generated_workouts (
                user_id BIGINT NOT NULL,
                workout_date DATE NOT NULL,
                title VARCHAR(180) NOT NULL,
                intro VARCHAR(600) NOT NULL,
                sport_label VARCHAR(80) NOT NULL,
                day_label VARCHAR(80) NOT NULL,
                mode VARCHAR(80) NOT NULL,
                minutes INT NOT NULL,
                routine_text LONGTEXT NOT NULL,
                items_json LONGTEXT NULL,
                updated_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (user_id, workout_date),
                KEY ix_generated_workouts_user_date (user_id, workout_date),
                CONSTRAINT fk_generated_workouts_user FOREIGN KEY (user_id)
                    REFERENCES users (id)
                    ON DELETE CASCADE
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS ai_usage_logs (
                id BIGINT NOT NULL AUTO_INCREMENT,
                provider VARCHAR(40) NOT NULL,
                endpoint VARCHAR(120) NOT NULL,
                model VARCHAR(120) NOT NULL,
                input_tokens INT NOT NULL,
                output_tokens INT NOT NULL,
                total_tokens INT NOT NULL,
                success TINYINT(1) NOT NULL,
                created_at VARCHAR(40) NOT NULL,
                PRIMARY KEY (id),
                KEY ix_ai_usage_created (created_at),
                KEY ix_ai_usage_endpoint (endpoint)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_unicode_ci;
            """;
        command.ExecuteNonQuery();

    }

    public DbUser? CreateUser(string nombre, string usuario, string clave, string rol, string? correo = null, string? telefono = null)
    {
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var hash = HashPassword(clave, salt);

        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO users (nombre, usuario, correo, telefono, password_hash, salt, rol, created_at)
                VALUES (@nombre, @usuario, @correo, @telefono, @hash, @salt, @rol, @createdAt);
                SELECT LAST_INSERT_ID();
                """;
            command.Parameters.AddWithValue("@nombre", nombre);
            command.Parameters.AddWithValue("@usuario", usuario);
            command.Parameters.AddWithValue("@correo", string.IsNullOrWhiteSpace(correo) ? DBNull.Value : correo);
            command.Parameters.AddWithValue("@telefono", string.IsNullOrWhiteSpace(telefono) ? DBNull.Value : telefono);
            command.Parameters.AddWithValue("@hash", hash);
            command.Parameters.AddWithValue("@salt", salt);
            command.Parameters.AddWithValue("@rol", rol);
            command.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));
            var id = Convert.ToInt64(command.ExecuteScalar() ?? 0L);
            return new DbUser(id, nombre, usuario, rol, correo, telefono);
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            return null;
        }
    }

    public DbUser EnsureUserAccount(string nombre, string usuario, string clave, string rol, string? correo = null, string? telefono = null)
    {
        var existing = GetUserByUsername(usuario);
        if (existing is null)
        {
            return CreateUser(nombre, usuario, clave, rol, correo, telefono)
                ?? GetUserByUsername(usuario)
                ?? throw new InvalidOperationException("No se pudo crear la cuenta requerida.");
        }

        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var hash = HashPassword(clave, salt);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        var correoValue = string.IsNullOrWhiteSpace(correo) ? (object?)existing.Correo ?? DBNull.Value : correo;
        var telefonoValue = string.IsNullOrWhiteSpace(telefono) ? (object?)existing.Telefono ?? DBNull.Value : telefono;
        command.CommandText = """
            UPDATE users
            SET nombre = @nombre,
                correo = @correo,
                telefono = @telefono,
                password_hash = @hash,
                salt = @salt,
                rol = @rol
            WHERE id = @id;
            """;
        command.Parameters.AddWithValue("@nombre", nombre);
        command.Parameters.AddWithValue("@correo", correoValue);
        command.Parameters.AddWithValue("@telefono", telefonoValue);
        command.Parameters.AddWithValue("@hash", hash);
        command.Parameters.AddWithValue("@salt", salt);
        command.Parameters.AddWithValue("@rol", rol);
        command.Parameters.AddWithValue("@id", existing.Id);
        command.ExecuteNonQuery();
        return GetUserById(existing.Id) ?? existing;
    }

    public DbUser? GetUserById(long id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, nombre, usuario, rol, correo, telefono FROM users WHERE id = @id LIMIT 1;";
        command.Parameters.AddWithValue("@id", id);

        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new DbUser(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5))
            : null;
    }

    public DbUser? GetUserByUsername(string usuario)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, nombre, usuario, rol, correo, telefono FROM users WHERE usuario = @usuario LIMIT 1;";
        command.Parameters.AddWithValue("@usuario", usuario);

        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new DbUser(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5))
            : null;
    }

    public DbUser? FindUserForAdmin(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        if (long.TryParse(query.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return GetUserById(id);
        }

        var normalized = NormalizeAdminSearch(query);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, nombre, usuario, rol, correo, telefono
            FROM users
            WHERE REPLACE(LOWER(usuario), ' ', '') = @normalized
               OR REPLACE(LOWER(nombre), ' ', '') = @normalized
               OR LOWER(usuario) LIKE @like
               OR LOWER(nombre) LIKE @like
            ORDER BY
                CASE
                    WHEN REPLACE(LOWER(usuario), ' ', '') = @normalized THEN 0
                    WHEN REPLACE(LOWER(nombre), ' ', '') = @normalized THEN 1
                    ELSE 2
                END,
                id
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@normalized", normalized);
        command.Parameters.AddWithValue("@like", "%" + query.Trim().ToLowerInvariant() + "%");

        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new DbUser(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5))
            : null;
    }

    public IReadOnlyList<AdminUserSummary> ListUserSummaries(int limit = 80)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, nombre, usuario, rol, correo, telefono, created_at
            FROM users
            ORDER BY id DESC
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 200));

        using var reader = command.ExecuteReader();
        var users = new List<AdminUserSummary>();
        while (reader.Read())
        {
            users.Add(new AdminUserSummary(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6)));
        }

        return users;
    }

    public bool DeleteUser(long userId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM users WHERE id = @id AND rol <> 'admin';";
        command.Parameters.AddWithValue("@id", userId);
        return command.ExecuteNonQuery() > 0;
    }

    public DbUser? UpdateUserRole(long userId, string role)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE users SET rol = @rol WHERE id = @id;";
        command.Parameters.AddWithValue("@rol", role);
        command.Parameters.AddWithValue("@id", userId);
        command.ExecuteNonQuery();
        return GetUserById(userId);
    }

    public void SaveSessionToken(string token, long userId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO auth_sessions (token, user_id, created_at, last_seen_at)
            VALUES (@token, @userId, @now, @now)
            ON DUPLICATE KEY UPDATE user_id = VALUES(user_id), last_seen_at = VALUES(last_seen_at);
            """;
        command.Parameters.AddWithValue("@token", token);
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public DbUser? GetUserBySessionToken(string token)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT u.id, u.nombre, u.usuario, u.rol, u.correo, u.telefono
            FROM auth_sessions s
            INNER JOIN users u ON u.id = s.user_id
            WHERE s.token = @token
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("@token", token);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new DbUser(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    public void DeleteSessionToken(string token)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM auth_sessions WHERE token = @token;";
        command.Parameters.AddWithValue("@token", token);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AppStateEntry> GetAppState(long userId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT state_key, state_json
            FROM user_app_state
            WHERE user_id = @userId
            ORDER BY state_key;
            """;
        command.Parameters.AddWithValue("@userId", userId);

        using var reader = command.ExecuteReader();
        var entries = new List<AppStateEntry>();
        while (reader.Read())
        {
            entries.Add(new AppStateEntry(reader.GetString(0), reader.GetString(1)));
        }

        return entries;
    }

    public void SaveAppState(long userId, string key, string json)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO user_app_state (user_id, state_key, state_json, updated_at)
            VALUES (@userId, @key, @json, @updatedAt)
            ON DUPLICATE KEY UPDATE state_json = VALUES(state_json), updated_at = VALUES(updated_at);
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@json", string.IsNullOrWhiteSpace(json) ? "null" : json);
        command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public void DeleteAppState(long userId, string key)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM user_app_state WHERE user_id = @userId AND state_key = @key;";
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@key", key);
        command.ExecuteNonQuery();
    }

    public string? GetProfileJson(long userId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT profile_json FROM user_profiles WHERE user_id = @userId LIMIT 1;";
        command.Parameters.AddWithValue("@userId", userId);
        return command.ExecuteScalar() as string;
    }

    public DbUser? UpdateUserAndProfile(long userId, string nombre, string usuario, string? correo, string? telefono, string? clave, string profileJson)
    {
        try
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                if (string.IsNullOrWhiteSpace(clave))
                {
                    command.CommandText = "UPDATE users SET nombre = @nombre, usuario = @usuario, correo = @correo, telefono = @telefono WHERE id = @id;";
                }
                else
                {
                    var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    var hash = HashPassword(clave, salt);
                    command.CommandText = "UPDATE users SET nombre = @nombre, usuario = @usuario, correo = @correo, telefono = @telefono, password_hash = @hash, salt = @salt WHERE id = @id;";
                    command.Parameters.AddWithValue("@hash", hash);
                    command.Parameters.AddWithValue("@salt", salt);
                }
                command.Parameters.AddWithValue("@nombre", nombre);
                command.Parameters.AddWithValue("@usuario", usuario);
                command.Parameters.AddWithValue("@correo", string.IsNullOrWhiteSpace(correo) ? DBNull.Value : correo);
                command.Parameters.AddWithValue("@telefono", string.IsNullOrWhiteSpace(telefono) ? DBNull.Value : telefono);
                command.Parameters.AddWithValue("@id", userId);
                command.ExecuteNonQuery();
            }

            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO user_profiles (user_id, profile_json, updated_at)
                    VALUES (@userId, @profileJson, @updatedAt)
                    ON DUPLICATE KEY UPDATE profile_json = VALUES(profile_json), updated_at = VALUES(updated_at);
                    """;
                command.Parameters.AddWithValue("@userId", userId);
                command.Parameters.AddWithValue("@profileJson", profileJson);
                command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("O"));
                command.ExecuteNonQuery();
            }

            transaction.Commit();
            return GetUserById(userId);
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            return null;
        }
    }

    public DbUser? ValidateUser(string usuario, string clave)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, nombre, usuario, password_hash, salt, rol, correo, telefono FROM users WHERE usuario = @usuario LIMIT 1;";
        command.Parameters.AddWithValue("@usuario", usuario);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var hash = reader.GetString(3);
        var salt = reader.GetString(4);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(hash), Encoding.UTF8.GetBytes(HashPassword(clave, salt))))
        {
            return null;
        }

        return new DbUser(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7));
    }

    public DbStats GetStats()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              (SELECT COUNT(*) FROM users),
              (SELECT COALESCE(SUM(CASE WHEN rol = 'admin' THEN 1 ELSE 0 END), 0) FROM users),
              (SELECT COUNT(*) FROM auth_sessions),
              (SELECT COUNT(*) FROM generated_meals),
              (SELECT COUNT(*) FROM meal_logs WHERE consumed = 1),
              ((SELECT COUNT(*) FROM generated_workouts) + (SELECT COUNT(*) FROM exercise_logs WHERE done = 1)),
              (SELECT COUNT(*) FROM ai_usage_logs),
              (SELECT COALESCE(SUM(total_tokens), 0) FROM ai_usage_logs);
            """;
        using var reader = command.ExecuteReader();
        reader.Read();
        return new DbStats(
            Convert.ToInt32(reader.GetValue(0)),
            Convert.ToInt32(reader.GetValue(1)),
            Convert.ToInt32(reader.GetValue(2)),
            Convert.ToInt32(reader.GetValue(3)),
            Convert.ToInt32(reader.GetValue(4)),
            Convert.ToInt32(reader.GetValue(5)),
            Convert.ToInt32(reader.GetValue(6)),
            Convert.ToInt32(reader.GetValue(7)));
    }

    public void SaveAiUsage(AiUsageLog usage)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ai_usage_logs (provider, endpoint, model, input_tokens, output_tokens, total_tokens, success, created_at)
            VALUES (@provider, @endpoint, @model, @inputTokens, @outputTokens, @totalTokens, @success, @createdAt);
            """;
        command.Parameters.AddWithValue("@provider", usage.Provider);
        command.Parameters.AddWithValue("@endpoint", usage.Endpoint);
        command.Parameters.AddWithValue("@model", usage.Model);
        command.Parameters.AddWithValue("@inputTokens", Math.Max(0, usage.InputTokens));
        command.Parameters.AddWithValue("@outputTokens", Math.Max(0, usage.OutputTokens));
        command.Parameters.AddWithValue("@totalTokens", Math.Max(0, usage.InputTokens + usage.OutputTokens));
        command.Parameters.AddWithValue("@success", usage.Success);
        command.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IEnumerable<string> ListUsers(bool onlyAdmins)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = onlyAdmins
            ? "SELECT id, nombre, usuario, rol, created_at FROM users WHERE rol = 'admin' ORDER BY id;"
            : "SELECT id, nombre, usuario, rol, created_at FROM users ORDER BY id;";

        using var reader = command.ExecuteReader();
        var lines = new List<string>();
        while (reader.Read())
        {
            lines.Add($"{reader.GetInt64(0)} | {reader.GetString(1)} | {reader.GetString(2)} | {reader.GetString(3)} | {reader.GetString(4)}");
        }

        return lines.Count > 0 ? lines : ["Sin usuarios encontrados."];
    }

    public IReadOnlyList<MealLogEntry> GetMealLogs(long userId, string date)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DATE_FORMAT(meal_date, '%Y-%m-%d'), meal_key, label, name, kcal, protein, carbs, fat, consumed, recipe
            FROM meal_logs
            WHERE user_id = @userId AND meal_date = @date
            ORDER BY FIELD(meal_key, 'desayuno', 'comida', 'cena', 'lunch'), meal_key;
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@date", date);

        using var reader = command.ExecuteReader();
        var entries = new List<MealLogEntry>();
        while (reader.Read())
        {
            entries.Add(new MealLogEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetBoolean(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return entries;
    }

    public IReadOnlyList<MealLogEntry> GetMealLogsRange(long userId, string startDate, string endDate)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DATE_FORMAT(meal_date, '%Y-%m-%d'), meal_key, label, name, kcal, protein, carbs, fat, consumed, recipe
            FROM meal_logs
            WHERE user_id = @userId AND meal_date BETWEEN @startDate AND @endDate
            ORDER BY meal_date DESC, FIELD(meal_key, 'desayuno', 'comida', 'cena', 'lunch'), meal_key;
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@startDate", startDate);
        command.Parameters.AddWithValue("@endDate", endDate);

        using var reader = command.ExecuteReader();
        var entries = new List<MealLogEntry>();
        while (reader.Read())
        {
            entries.Add(new MealLogEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetBoolean(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return entries;
    }

    public void SaveMealLog(long userId, MealLogRequest meal)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO meal_logs (user_id, meal_date, meal_key, label, name, kcal, protein, carbs, fat, consumed, recipe, updated_at)
            VALUES (@userId, @date, @mealKey, @label, @name, @kcal, @protein, @carbs, @fat, @consumed, @recipe, @updatedAt)
            ON DUPLICATE KEY UPDATE
                label = VALUES(label),
                name = VALUES(name),
                kcal = VALUES(kcal),
                protein = VALUES(protein),
                carbs = VALUES(carbs),
                fat = VALUES(fat),
                consumed = VALUES(consumed),
                recipe = VALUES(recipe),
                updated_at = VALUES(updated_at);
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@date", meal.Date);
        command.Parameters.AddWithValue("@mealKey", meal.MealKey);
        command.Parameters.AddWithValue("@label", meal.Label);
        command.Parameters.AddWithValue("@name", meal.Name);
        command.Parameters.AddWithValue("@kcal", meal.Kcal);
        command.Parameters.AddWithValue("@protein", meal.Protein);
        command.Parameters.AddWithValue("@carbs", meal.Carbs);
        command.Parameters.AddWithValue("@fat", meal.Fat);
        command.Parameters.AddWithValue("@consumed", meal.Consumed);
        command.Parameters.AddWithValue("@recipe", string.IsNullOrWhiteSpace(meal.Recipe) ? DBNull.Value : meal.Recipe);
        command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<GeneratedMealEntry> GetGeneratedMeals(long userId, string date, int days)
    {
        var endDate = ParseDateOrToday(date);
        var startDate = endDate.AddDays(-Math.Max(0, days - 1));

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DATE_FORMAT(meal_date, '%Y-%m-%d'), meal_key, label, name, detail, kcal, protein, carbs, fat, recipe, tag, shopping_list
            FROM generated_meals
            WHERE user_id = @userId AND meal_date BETWEEN @startDate AND @endDate
            ORDER BY meal_date DESC, FIELD(meal_key, 'desayuno', 'comida', 'cena', 'lunch'), meal_key;
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@startDate", startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@endDate", endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        using var reader = command.ExecuteReader();
        var entries = new List<GeneratedMealEntry>();
        while (reader.Read())
        {
            entries.Add(new GeneratedMealEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetInt32(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11)));
        }

        return entries;
    }

    public void SaveGeneratedMeal(long userId, GeneratedMealRequest meal)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO generated_meals (user_id, meal_date, meal_key, label, name, detail, kcal, protein, carbs, fat, tag, recipe, shopping_list, updated_at)
            VALUES (@userId, @date, @mealKey, @label, @name, @detail, @kcal, @protein, @carbs, @fat, @tag, @recipe, @shoppingList, @updatedAt)
            ON DUPLICATE KEY UPDATE
                recipe = CASE
                    WHEN VALUES(recipe) IS NOT NULL THEN VALUES(recipe)
                    WHEN generated_meals.name <> VALUES(name) OR generated_meals.detail <> VALUES(detail) OR generated_meals.kcal <> VALUES(kcal) THEN NULL
                    ELSE generated_meals.recipe
                END,
                shopping_list = CASE
                    WHEN VALUES(shopping_list) IS NOT NULL THEN VALUES(shopping_list)
                    WHEN generated_meals.name <> VALUES(name) OR generated_meals.detail <> VALUES(detail) OR generated_meals.kcal <> VALUES(kcal) THEN NULL
                    ELSE generated_meals.shopping_list
                END,
                label = VALUES(label),
                name = VALUES(name),
                detail = VALUES(detail),
                kcal = VALUES(kcal),
                protein = VALUES(protein),
                carbs = VALUES(carbs),
                fat = VALUES(fat),
                tag = VALUES(tag),
                updated_at = VALUES(updated_at);
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@date", meal.Date);
        command.Parameters.AddWithValue("@mealKey", meal.MealKey);
        command.Parameters.AddWithValue("@label", meal.Label);
        command.Parameters.AddWithValue("@name", meal.Name);
        command.Parameters.AddWithValue("@detail", meal.Detail);
        command.Parameters.AddWithValue("@kcal", meal.Kcal);
        command.Parameters.AddWithValue("@protein", meal.Protein);
        command.Parameters.AddWithValue("@carbs", meal.Carbs);
        command.Parameters.AddWithValue("@fat", meal.Fat);
        command.Parameters.AddWithValue("@tag", string.IsNullOrWhiteSpace(meal.Tag) ? DBNull.Value : meal.Tag);
        command.Parameters.AddWithValue("@recipe", string.IsNullOrWhiteSpace(meal.Recipe) ? DBNull.Value : meal.Recipe);
        command.Parameters.AddWithValue("@shoppingList", string.IsNullOrWhiteSpace(meal.ShoppingList) ? DBNull.Value : meal.ShoppingList);
        command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<ExerciseLogEntry> GetExerciseLogs(long userId, string date, int days)
    {
        var endDate = ParseDateOrToday(date);
        var startDate = endDate.AddDays(-Math.Max(0, days - 1));

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DATE_FORMAT(exercise_date, '%Y-%m-%d'), exercise_key, source, sport, title, detail, metric, done, calories, kilometers, muscle_score, duration_minutes, summary
            FROM exercise_logs
            WHERE user_id = @userId AND exercise_date BETWEEN @startDate AND @endDate
            ORDER BY exercise_date DESC, exercise_key;
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@startDate", startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@endDate", endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        using var reader = command.ExecuteReader();
        var entries = new List<ExerciseLogEntry>();
        while (reader.Read())
        {
            entries.Add(new ExerciseLogEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetBoolean(7),
                reader.GetInt32(8),
                reader.GetDecimal(9),
                reader.GetDecimal(10),
                reader.GetInt32(11),
                reader.IsDBNull(12) ? null : reader.GetString(12)));
        }

        return entries;
    }

    public void SaveExerciseLog(long userId, ExerciseLogRequest log)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO exercise_logs (user_id, exercise_date, exercise_key, source, sport, title, detail, metric, done, calories, kilometers, muscle_score, duration_minutes, summary, updated_at)
            VALUES (@userId, @date, @exerciseKey, @source, @sport, @title, @detail, @metric, @done, @calories, @kilometers, @muscleScore, @durationMinutes, @summary, @updatedAt)
            ON DUPLICATE KEY UPDATE
                source = VALUES(source),
                sport = VALUES(sport),
                title = VALUES(title),
                detail = VALUES(detail),
                metric = VALUES(metric),
                done = VALUES(done),
                calories = VALUES(calories),
                kilometers = VALUES(kilometers),
                muscle_score = VALUES(muscle_score),
                duration_minutes = VALUES(duration_minutes),
                summary = VALUES(summary),
                updated_at = VALUES(updated_at);
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@date", log.Date);
        command.Parameters.AddWithValue("@exerciseKey", log.ExerciseKey.Trim());
        command.Parameters.AddWithValue("@source", string.IsNullOrWhiteSpace(log.Source) ? DBNull.Value : log.Source.Trim());
        command.Parameters.AddWithValue("@sport", string.IsNullOrWhiteSpace(log.Sport) ? "gimnasio" : log.Sport.Trim());
        command.Parameters.AddWithValue("@title", log.Title.Trim());
        command.Parameters.AddWithValue("@detail", string.IsNullOrWhiteSpace(log.Detail) ? "Ejercicio registrado." : log.Detail.Trim());
        command.Parameters.AddWithValue("@metric", string.IsNullOrWhiteSpace(log.Metric) ? DBNull.Value : log.Metric.Trim());
        command.Parameters.AddWithValue("@done", log.Done);
        command.Parameters.AddWithValue("@calories", Math.Max(0, log.Calories));
        command.Parameters.AddWithValue("@kilometers", Math.Max(0m, log.Kilometers));
        command.Parameters.AddWithValue("@muscleScore", Math.Max(0m, log.MuscleScore));
        command.Parameters.AddWithValue("@durationMinutes", Math.Max(0, log.DurationMinutes));
        command.Parameters.AddWithValue("@summary", string.IsNullOrWhiteSpace(log.Summary) ? DBNull.Value : log.Summary.Trim());
        command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<GeneratedWorkoutEntry> GetGeneratedWorkouts(long userId, string date, int days)
    {
        var endDate = ParseDateOrToday(date);
        var startDate = endDate.AddDays(-Math.Max(0, days - 1));

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DATE_FORMAT(workout_date, '%Y-%m-%d'), title, intro, sport_label, day_label, mode, minutes, routine_text, items_json
            FROM generated_workouts
            WHERE user_id = @userId AND workout_date BETWEEN @startDate AND @endDate
            ORDER BY workout_date DESC;
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@startDate", startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@endDate", endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        using var reader = command.ExecuteReader();
        var entries = new List<GeneratedWorkoutEntry>();
        while (reader.Read())
        {
            entries.Add(new GeneratedWorkoutEntry(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt32(6),
                reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return entries;
    }

    public void SaveGeneratedWorkout(long userId, GeneratedWorkoutRequest workout)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO generated_workouts (user_id, workout_date, title, intro, sport_label, day_label, mode, minutes, routine_text, items_json, updated_at)
            VALUES (@userId, @date, @title, @intro, @sportLabel, @dayLabel, @mode, @minutes, @routineText, @itemsJson, @updatedAt)
            ON DUPLICATE KEY UPDATE
                title = VALUES(title),
                intro = VALUES(intro),
                sport_label = VALUES(sport_label),
                day_label = VALUES(day_label),
                mode = VALUES(mode),
                minutes = VALUES(minutes),
                routine_text = VALUES(routine_text),
                items_json = VALUES(items_json),
                updated_at = VALUES(updated_at);
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@date", workout.Date);
        command.Parameters.AddWithValue("@title", TruncateDbText(workout.Title, 180, "Rutina de hoy"));
        command.Parameters.AddWithValue("@intro", TruncateDbText(workout.Intro, 600, "Rutina del día."));
        command.Parameters.AddWithValue("@sportLabel", TruncateDbText(workout.SportLabel, 80, "gimnasio"));
        command.Parameters.AddWithValue("@dayLabel", TruncateDbText(workout.DayLabel, 80, "hoy"));
        command.Parameters.AddWithValue("@mode", TruncateDbText(workout.Mode, 80, "entreno"));
        command.Parameters.AddWithValue("@minutes", Math.Clamp(workout.Minutes, 0, 240));
        command.Parameters.AddWithValue("@routineText", string.IsNullOrWhiteSpace(workout.RoutineText) ? "Rutina pendiente." : workout.RoutineText.Trim());
        command.Parameters.AddWithValue("@itemsJson", string.IsNullOrWhiteSpace(workout.ItemsJson) ? DBNull.Value : workout.ItemsJson);
        command.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<GeneratedRecipeEntry> GetGeneratedRecipes(long userId, string date, int days)
    {
        var endDate = ParseDateOrToday(date);
        var startDate = endDate.AddDays(-Math.Max(0, days - 1));

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, DATE_FORMAT(recipe_date, '%Y-%m-%d'), meal_key, meal_label, title, recipe_text, source, created_at
            FROM generated_recipes
            WHERE user_id = @userId AND recipe_date BETWEEN @startDate AND @endDate
            ORDER BY recipe_date DESC, id DESC
            LIMIT 60;
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@startDate", startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("@endDate", endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        using var reader = command.ExecuteReader();
        var entries = new List<GeneratedRecipeEntry>();
        while (reader.Read())
        {
            entries.Add(new GeneratedRecipeEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetString(7)));
        }

        return entries;
    }

    public void SaveGeneratedRecipe(long userId, GeneratedRecipeRequest recipe)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO generated_recipes (user_id, recipe_date, meal_key, meal_label, title, recipe_text, source, created_at)
            VALUES (@userId, @date, @mealKey, @mealLabel, @title, @text, @source, @createdAt);
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@date", recipe.Date);
        command.Parameters.AddWithValue("@mealKey", string.IsNullOrWhiteSpace(recipe.MealKey) ? DBNull.Value : recipe.MealKey);
        command.Parameters.AddWithValue("@mealLabel", string.IsNullOrWhiteSpace(recipe.MealLabel) ? DBNull.Value : recipe.MealLabel);
        command.Parameters.AddWithValue("@title", recipe.Title.Trim());
        command.Parameters.AddWithValue("@text", recipe.Text.Trim());
        command.Parameters.AddWithValue("@source", string.IsNullOrWhiteSpace(recipe.Source) ? DBNull.Value : recipe.Source);
        command.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public void EnsureAchievement(long userId, string key, string title, string detail)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO user_achievements (user_id, achievement_key, title, detail, earned_at)
            VALUES (@userId, @key, @title, @detail, @earnedAt)
            ON DUPLICATE KEY UPDATE
                title = VALUES(title),
                detail = VALUES(detail);
            """;
        command.Parameters.AddWithValue("@userId", userId);
        command.Parameters.AddWithValue("@key", key);
        command.Parameters.AddWithValue("@title", title);
        command.Parameters.AddWithValue("@detail", detail);
        command.Parameters.AddWithValue("@earnedAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AchievementEntry> GetAchievements(long userId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT achievement_key, title, detail, earned_at
            FROM user_achievements
            WHERE user_id = @userId
            ORDER BY earned_at DESC;
            """;
        command.Parameters.AddWithValue("@userId", userId);

        using var reader = command.ExecuteReader();
        var entries = new List<AchievementEntry>();
        while (reader.Read())
        {
            entries.Add(new AchievementEntry(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }

        return entries;
    }

    public IEnumerable<string> GetSchemaSummary()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COLUMN_NAME, COLUMN_TYPE
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = @database AND TABLE_NAME = 'users'
            ORDER BY ORDINAL_POSITION;
            """;
        command.Parameters.AddWithValue("@database", _database);

        using var reader = command.ExecuteReader();
        var lines = new List<string> { "Base MariaDB: " + _database, "Tabla: users" };
        while (reader.Read())
        {
            lines.Add($"- {reader.GetString(0)} ({reader.GetString(1)})");
        }

        lines.Add("Tabla: user_profiles");
        lines.Add("Tabla: user_app_state");
        lines.Add("Tabla: meal_logs");
        lines.Add("Tabla: generated_meals");
        lines.Add("Tabla: exercise_logs");
        lines.Add("Tabla: generated_workouts");
        lines.Add("Tabla: generated_recipes");
        lines.Add("Tabla: user_achievements");
        lines.Add("Tabla: ai_usage_logs");

        return lines;
    }

    private void EnsureDatabase()
    {
        var builder = new MySqlConnectionStringBuilder(_connectionString);
        builder.Database = string.Empty;

        using var connection = new MySqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE IF NOT EXISTS {QuoteIdentifier(_database)} CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;";
        command.ExecuteNonQuery();
    }

    private static DateTime ParseDateOrToday(string value)
    {
        return DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.Date
            : DateTime.Today;
    }

    private static string NormalizeAdminSearch(string value)
    {
        return Regex.Replace(value.Trim().ToLowerInvariant(), @"\s+", "");
    }

    private MySqlConnection OpenConnection()
    {
        var connection = new MySqlConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || !Regex.IsMatch(identifier, "^[A-Za-z0-9_]+$"))
        {
            throw new InvalidOperationException("Nombre de base de datos invalido.");
        }

        return "`" + identifier.Replace("`", "``") + "`";
    }

    private static string TruncateDbText(string? value, int maxLength, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static string HashPassword(string clave, string salt)
    {
        var bytes = Rfc2898DeriveBytes.Pbkdf2(
            clave,
            Convert.FromHexString(salt),
            120_000,
            HashAlgorithmName.SHA256,
            32);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

internal static class SiteContent
{
public const string Html = """
<!doctype html>
<html lang="es">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>NutriMotion Expert</title>
  <style>
    :root {
      color-scheme: dark;
      --bg: #07101d;
      --shell: #0c1625;
      --panel: #111d2e;
      --panel-2: #162437;
      --line: rgba(148, 163, 184, .18);
      --text: #eef6ff;
      --muted: #93a4b8;
      --cyan: #33e0df;
      --pink: #ea4cc0;
      --violet: #9b5cff;
      --yellow: #f4c430;
      --green: #36d399;
      --red: #fb7185;
      --shadow: 0 24px 60px rgba(0, 0, 0, .32);
    }

    * { box-sizing: border-box; }

    body {
      margin: 0;
      min-height: 100vh;
      background:
        radial-gradient(circle at 12% 0%, rgba(51, 224, 223, .16), transparent 28%),
        radial-gradient(circle at 92% 0%, rgba(155, 92, 255, .16), transparent 26%),
        var(--bg);
      color: var(--text);
      font-family: "Segoe UI", system-ui, -apple-system, BlinkMacSystemFont, sans-serif;
    }

    button, input, select { font: inherit; }

    button {
      min-height: 38px;
      border: 0;
      border-radius: 10px;
      padding: 0 14px;
      background: linear-gradient(135deg, var(--cyan), var(--violet));
      color: #04111f;
      font-weight: 800;
      cursor: pointer;
    }

    button.secondary {
      background: rgba(255, 255, 255, .07);
      color: var(--text);
      border: 1px solid var(--line);
    }

    button.quiet {
      background: transparent;
      color: var(--muted);
      border: 1px solid transparent;
    }

    input, select {
      width: 100%;
      min-height: 40px;
      border: 1px solid var(--line);
      border-radius: 10px;
      padding: 8px 10px;
      background: rgba(255, 255, 255, .06);
      color: var(--text);
      outline: none;
    }

    select option { color: #111827; }

    label {
      display: block;
      margin: 11px 0 6px;
      color: var(--muted);
      font-size: .78rem;
      font-weight: 750;
    }

    .app-frame {
      width: min(1540px, calc(100% - 22px));
      min-height: calc(100vh - 22px);
      margin: 11px auto;
      display: grid;
      grid-template-columns: 236px minmax(0, 1fr);
      background: rgba(8, 17, 31, .84);
      border: 1px solid rgba(148, 163, 184, .20);
      border-radius: 14px;
      overflow: hidden;
      box-shadow: var(--shadow);
    }

    .sidebar {
      border-right: 1px solid var(--line);
      background: linear-gradient(180deg, rgba(15, 26, 43, .96), rgba(8, 17, 31, .96));
      padding: 18px 12px;
      display: flex;
      flex-direction: column;
      gap: 16px;
    }

    .brand {
      display: flex;
      align-items: center;
      gap: 10px;
      padding: 8px 10px;
      font-weight: 900;
      font-size: 1.05rem;
    }

    .brand-icon {
      width: 34px;
      height: 34px;
      border-radius: 12px;
      background: url("/assets/icons.png") 4.41% 7.48% / 1316.36% auto no-repeat;
    }

    .ico {
      width: 26px;
      height: 26px;
      display: block;
      background-color: rgba(255,255,255,.06);
      background-image: url("/assets/icons.png");
      background-size: 1316.36% auto;
      background-repeat: no-repeat;
      border: 1px solid rgba(255,255,255,.10);
      border-radius: 9px;
      opacity: .92;
    }
    .ico-brand { background-position: 4.41% 7.48%; }
    .ico-dashboard { background-position: 14.58% 7.48%; }
    .ico-recipes { background-position: 24.74% 7.48%; }
    .ico-utensils { background-position: 34.90% 7.48%; }
    .ico-shop { background-position: 45.07% 7.48%; }
    .ico-training { background-position: 55.23% 7.48%; }
    .ico-progress { background-position: 65.40% 7.48%; }
    .ico-chat { background-position: 75.56% 7.48%; }
    .ico-search { background-position: 85.72% 7.48%; }
    .ico-plan { background-position: 95.89% 7.48%; }
    .ico-user { background-position: 14.58% 21.21%; }
    .ico-arrow { background-position: 55.23% 21.21%; }
    .ico-graph { background-position: 85.72% 21.21%; }
    .ico-flame,
    .ico-streak { background-position: 4.41% 34.94%; }
    .ico-check { background-position: 24.74% 34.94%; }
    .ico-send,
    .ico-ai { background-position: 65.40% 34.94%; }
    .ico-refresh { background-position: 75.56% 34.94%; }
    .ico-eye { background-position: 85.72% 34.94%; }
    .ico-ring { background-position: 4.41% 48.67%; }
    .ico-water { background-position: 14.58% 48.67%; }
    .ico-shoe { background-position: 24.74% 48.67%; }
    .ico-target { background-position: 75.56% 48.67%; }
    .ico-star { background-position: 85.72% 48.67%; }
    .ico-shield { background-position: 95.89% 48.67%; }
    .ico-heart { background-position: 4.41% 62.40%; }
    .ico-bowl { background-position: 75.56% 62.40%; }
    .ico-info { background-position: 75.56% 76.13%; }
    .ico-calendar-check { background-position: 4.41% 89.86%; }
    .ico-file { background-position: 24.74% 89.86%; }
    .ico-lock { background-position: 65.40% 89.86%; }
    .ico-unlock { background-position: 75.56% 89.86%; }
    .ico-admin { background-position: 85.72% 89.86%; }

    .nav {
      display: grid;
      gap: 6px;
    }

    .nav button {
      display: grid;
      grid-template-columns: 28px 1fr;
      gap: 8px;
      align-items: center;
      width: 100%;
      min-height: 44px;
      background: transparent;
      color: var(--muted);
      border: 1px solid transparent;
      text-align: left;
      font-weight: 750;
    }

    .nav button.active {
      color: var(--text);
      background: rgba(51, 224, 223, .12);
      border-color: rgba(51, 224, 223, .25);
      box-shadow: inset 3px 0 0 var(--cyan);
    }

    .side-card {
      margin-top: auto;
      border: 1px solid var(--line);
      border-radius: 12px;
      background: rgba(255, 255, 255, .05);
      padding: 12px;
    }

    .side-card strong { display: block; margin-bottom: 4px; }
    .side-card span { color: var(--muted); font-size: .82rem; }

    .main {
      min-width: 0;
      display: grid;
      grid-template-rows: auto 1fr;
    }

    .topbar {
      min-height: 70px;
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 14px;
      padding: 14px 18px;
      border-bottom: 1px solid var(--line);
      background: rgba(7, 16, 29, .58);
    }

    .search {
      width: min(520px, 100%);
      position: relative;
    }

    .search input { padding-left: 38px; }
    .search span { position: absolute; left: 13px; top: 9px; color: var(--muted); }

    .top-actions {
      display: flex;
      align-items: center;
      gap: 10px;
      justify-content: flex-end;
      flex-wrap: wrap;
    }

    .top-actions button {
      display: inline-flex;
      align-items: center;
      gap: 8px;
    }

    .top-actions button .ico {
      width: 24px;
      height: 24px;
      border-radius: 8px;
    }

    .profile {
      display: flex;
      align-items: center;
      gap: 10px;
      min-width: 188px;
      cursor: pointer;
      border-radius: 12px;
      padding: 6px 8px;
      border: 1px solid transparent;
    }

    .profile:hover {
      border-color: rgba(51, 224, 223, .24);
      background: rgba(51, 224, 223, .07);
    }

    .avatar {
      width: 40px;
      height: 40px;
      border-radius: 999px;
      display: block;
      object-fit: cover;
      background: rgba(255,255,255,.08);
      border: 1px solid rgba(255,255,255,.18);
    }

    .profile strong { display: block; font-size: .9rem; }
    .profile span { display: block; color: var(--muted); font-size: .78rem; }

    .page {
      padding: 18px;
      display: grid;
      gap: 16px;
    }

    .grid {
      display: grid;
      grid-template-columns: minmax(0, 1.35fr) minmax(330px, .65fr);
      gap: 16px;
      align-items: start;
    }

    #dashboardSection {
      grid-template-columns: minmax(0, 1fr);
    }

    .panel {
      background: rgba(17, 29, 46, .88);
      border: 1px solid var(--line);
      border-radius: 14px;
      padding: 16px;
      box-shadow: 0 18px 38px rgba(0, 0, 0, .16);
    }

    .panel-title {
      display: flex;
      justify-content: space-between;
      align-items: start;
      gap: 12px;
      margin-bottom: 14px;
    }

    .panel-title h2, .panel-title h3 {
      margin: 0;
      font-size: 1rem;
    }

    .panel-title p {
      margin: 5px 0 0;
      color: var(--muted);
      font-size: .84rem;
      line-height: 1.35;
    }

    .pill {
      display: inline-flex;
      align-items: center;
      min-height: 26px;
      padding: 0 9px;
      border-radius: 999px;
      background: rgba(51, 224, 223, .12);
      color: var(--cyan);
      font-size: .75rem;
      font-weight: 850;
      white-space: nowrap;
    }

    .meal-row {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: 10px;
    }

    .today-focus {
      display: grid;
      gap: 16px;
    }

    .today-hero {
      display: grid;
      grid-template-columns: minmax(0, 1fr) minmax(220px, .42fr);
      gap: 16px;
      align-items: stretch;
    }

    .today-summary {
      min-height: 188px;
      display: grid;
      align-content: space-between;
      gap: 16px;
      border: 1px solid rgba(51, 224, 223, .24);
      border-radius: 14px;
      padding: 18px;
      background:
        linear-gradient(135deg, rgba(51, 224, 223, .13), rgba(155, 92, 255, .09)),
        rgba(255,255,255,.05);
    }

    .today-summary h2 {
      margin: 0;
      font-size: 1.55rem;
      line-height: 1.15;
    }

    .today-summary p {
      margin: 8px 0 0;
      color: var(--muted);
      line-height: 1.45;
    }

    .routine-card {
      min-height: 188px;
      display: grid;
      align-content: space-between;
    }

    .routine-card strong {
      display: block;
      font-size: 1.08rem;
      margin-bottom: 8px;
    }

    .today-dishes {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: 10px;
    }

    .dish-card {
      min-height: 172px;
      display: grid;
      align-content: space-between;
      gap: 10px;
      border: 1px solid var(--line);
      border-radius: 12px;
      padding: 13px;
      background: rgba(255,255,255,.05);
    }

    .dish-card.consumed {
      border-color: rgba(54, 211, 153, .48);
      background: rgba(54, 211, 153, .08);
      box-shadow: 0 0 0 1px rgba(54, 211, 153, .16), 0 16px 28px rgba(54, 211, 153, .06);
      position: relative;
    }

    .dish-card.consumed button,
    .dish-card button:disabled {
      opacity: .55;
      cursor: not-allowed;
      transform: none;
    }

    .dish-card.consumed::after {
      content: "Ya consumido";
      position: absolute;
      top: 10px;
      right: 10px;
      padding: 5px 8px;
      border-radius: 999px;
      background: rgba(54, 211, 153, .16);
      color: #8ff0c9;
      font-size: .68rem;
      font-weight: 900;
    }

    .exercise-dishes {
      margin-top: 14px;
    }

    .exercise-card .exercise-actions {
      display: flex;
      gap: 8px;
      flex-wrap: wrap;
      margin-top: 10px;
    }

    .exercise-card .exercise-actions button.active {
      border-color: rgba(51, 224, 223, .58);
      background: rgba(51, 224, 223, .16);
      color: var(--text);
    }

    .exercise-result {
      margin-top: 10px;
      padding: 9px 10px;
      border-radius: 10px;
      background: rgba(51, 224, 223, .08);
      color: var(--muted);
      font-size: .78rem;
      line-height: 1.35;
    }

    .exercise-result strong {
      color: var(--cyan);
      font-size: .82rem;
    }

    .metric-card strong {
      font-size: 1.8rem;
      color: var(--text);
    }

    .metric-card small {
      display: block;
      color: var(--muted);
      font-size: .76rem;
      margin-top: 4px;
    }

    .estimate-note {
      display: grid;
      grid-template-columns: auto 1fr auto;
      gap: 12px;
      align-items: center;
      margin: 0;
      padding: 12px 14px;
      border: 1px solid rgba(51, 224, 223, .22);
      border-radius: 12px;
      background: rgba(51, 224, 223, .08);
      color: var(--text);
    }

    .estimate-note strong { display: block; font-size: .95rem; line-height: 1.25; }
    .estimate-note span { display: block; color: var(--muted); font-size: .8rem; margin-top: 2px; }
    .estimate-note b { color: var(--cyan); font-size: 1.12rem; white-space: nowrap; }
    .estimate-note .note-icon {
      width: 34px;
      height: 34px;
      border-radius: 10px;
      display: grid;
      place-items: center;
      background: rgba(51, 224, 223, .14);
      color: var(--cyan);
      font-weight: 950;
    }

    .dish-card span {
      color: var(--cyan);
      font-size: .74rem;
      font-weight: 900;
      text-transform: uppercase;
    }

    .dish-card h3 {
      margin: 6px 0;
      font-size: .96rem;
      line-height: 1.24;
    }

    .dish-card p {
      margin: 0;
      color: var(--muted);
      font-size: .82rem;
      line-height: 1.38;
    }

    .dish-kcal {
      display: flex;
      align-items: baseline;
      gap: 7px;
      margin-bottom: 8px;
      color: var(--text);
    }

    .dish-kcal strong {
      font-size: 1.08rem;
      color: var(--cyan);
    }

    .dish-kcal span {
      color: var(--muted);
      font-size: .72rem;
      text-transform: none;
      font-weight: 800;
    }

    .meal-card {
      min-height: 238px;
      border: 1px solid var(--line);
      border-radius: 12px;
      overflow: hidden;
      background: rgba(255,255,255,.05);
    }

    .meal-card div { padding: 10px; }
    .meal-card strong { display: flex; justify-content: space-between; gap: 8px; font-size: .92rem; }
    .meal-card p { min-height: 42px; margin: 8px 0; color: var(--muted); font-size: .82rem; line-height: 1.35; }
    .meal-card span { color: var(--text); font-size: .82rem; font-weight: 800; }

    .macro {
      display: grid;
      grid-template-columns: minmax(96px, 118px) minmax(0, 1fr);
      gap: 14px;
      align-items: center;
    }

    .ring {
      width: min(118px, 100%);
      aspect-ratio: 1;
      border-radius: 999px;
      display: grid;
      place-items: center;
      background: conic-gradient(var(--cyan) 0 36%, var(--pink) 36% 62%, var(--yellow) 62% 80%, var(--violet) 80% 100%);
      position: relative;
    }

    .ring::after {
      content: "";
      position: absolute;
      inset: 18px;
      border-radius: inherit;
      background: var(--panel);
    }

    .ring strong {
      position: relative;
      z-index: 1;
      text-align: center;
      display: grid;
      place-items: center;
      width: 64px;
      line-height: 1;
      font-size: 1rem;
    }

    .ring small {
      display: block;
      color: var(--muted);
      font-size: .72rem;
      margin-top: 2px;
    }

    .macro-list { display: grid; gap: 12px; }
    .macro-item { min-width: 0; }
    .macro-item strong {
      display: grid;
      grid-template-columns: minmax(0, 1fr) auto;
      gap: 8px;
      align-items: center;
      font-size: .86rem;
    }
    .macro-item strong span {
      max-width: 88px;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
      text-align: right;
    }
    .track { height: 5px; border-radius: 999px; background: rgba(255,255,255,.08); overflow: hidden; margin-top: 8px; }
    .track span { display: block; height: 100%; width: var(--w); background: var(--c); border-radius: inherit; }

    .forms {
      display: grid;
      grid-template-columns: 360px minmax(0, 1fr);
      gap: 16px;
      align-items: start;
    }

    .grid-2 { display: grid; grid-template-columns: 1fr 1fr; gap: 10px; }

    .switch {
      display: flex;
      align-items: center;
      gap: 10px;
      min-height: 38px;
      color: var(--muted);
      font-weight: 750;
      font-size: .86rem;
      margin-top: 10px;
    }

    .switch input { width: 20px; min-height: 20px; accent-color: var(--cyan); }

    .form-actions {
      display: grid;
      grid-template-columns: 1fr auto;
      gap: 8px;
      margin-top: 14px;
    }

    .cards { display: grid; gap: 12px; }

    .card {
      border: 1px solid var(--line);
      border-radius: 12px;
      background: rgba(255,255,255,.05);
      padding: 14px;
    }

    .card h3 { margin: 0 0 8px; font-size: .98rem; }
    .card p { margin: 0; color: var(--muted); line-height: 1.45; }

    .chips { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 10px; }
    .chip { display: inline-flex; align-items: center; min-height: 25px; padding: 0 8px; border-radius: 999px; background: rgba(255,255,255,.08); color: var(--muted); font-size: .75rem; font-weight: 800; }

    .shopping-list { display: grid; gap: 8px; margin-top: 12px; }
    .shopping-group {
      display: grid;
      gap: 8px;
      padding: 10px;
      border: 1px solid rgba(255,255,255,.08);
      border-radius: 12px;
      background: rgba(255,255,255,.035);
    }
    .shopping-group h4 {
      margin: 0;
      color: var(--cyan);
      font-size: .78rem;
      line-height: 1.2;
      letter-spacing: 0;
    }
    .shopping-item {
      min-height: 42px;
      display: grid;
      grid-template-columns: 22px 1fr;
      gap: 10px;
      align-items: center;
      margin: 0;
      padding: 9px 10px;
      border: 1px solid var(--line);
      border-radius: 10px;
      background: rgba(255,255,255,.04);
      color: var(--text);
      font-size: .9rem;
    }
    .shopping-item input { width: 18px; min-height: 18px; accent-color: var(--cyan); }
    .shopping-item span {
      color: var(--text);
      font-size: .86rem;
      font-weight: 750;
      line-height: 1.35;
      text-transform: none;
      overflow-wrap: anywhere;
    }
    .shopping-item:has(input:checked) span { color: var(--muted); text-decoration: line-through; }

    .recipe-grid {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: 10px;
    }

    .recipe-card {
      display: grid;
      gap: 10px;
      align-content: start;
      min-height: 172px;
    }

    .recipe-card.expanded {
      grid-column: span 2;
    }

    .recipe-card header {
      display: flex;
      align-items: flex-start;
      justify-content: space-between;
      gap: 10px;
    }

    .recipe-card h3 {
      margin: 0;
    }

    .recipe-actions {
      display: flex;
      gap: 8px;
      flex-wrap: wrap;
      align-items: center;
      margin-top: auto;
    }

    .recipe-full {
      white-space: pre-wrap;
      color: #dbeafe;
      line-height: 1.58;
      max-height: 520px;
      overflow: auto;
      padding: 12px;
      border: 1px solid var(--line);
      border-radius: 12px;
      background: rgba(5, 11, 20, .62);
    }
    .recipe-text {
      white-space: pre-line;
      overflow-wrap: anywhere;
    }

    .progress-grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 10px; }

    .stat strong { display: block; font-size: 1.15rem; }
    .stat span { display: block; color: var(--muted); font-size: .78rem; margin-top: 3px; }
    .stat .icon-tile {
      width: 54px;
      height: 54px;
      border-radius: 16px;
      margin-bottom: 10px;
    }
    .stat .icon-tile .ico {
      width: 32px;
      height: 32px;
      border-radius: 11px;
    }

    .streak-hero {
      display: grid;
      grid-template-columns: auto minmax(0, 1fr) auto;
      gap: 22px;
      align-items: center;
      border-color: rgba(51,224,223,.24);
      background:
        linear-gradient(135deg, rgba(51,224,223,.12), rgba(155,92,255,.10)),
        rgba(255,255,255,.05);
      padding: 24px;
    }

    .streak-number {
      display: block;
      font-size: clamp(2.4rem, 6vw, 4.6rem);
      line-height: 1;
      color: var(--cyan);
    }

    .streak-ring {
      width: 118px;
      aspect-ratio: 1;
      border-radius: 999px;
      display: grid;
      place-items: center;
      background: conic-gradient(var(--cyan) var(--p), rgba(255,255,255,.10) 0);
      font-weight: 950;
      color: var(--text);
      border: 1px solid rgba(255,255,255,.10);
    }

    .icon-tile {
      width: 76px;
      height: 76px;
      border-radius: 22px;
      display: grid;
      place-items: center;
      background:
        linear-gradient(135deg, rgba(51,224,223,.18), rgba(155,92,255,.12)),
        rgba(255,255,255,.05);
      border: 1px solid rgba(51,224,223,.20);
    }

    .icon-tile .ico {
      width: 42px;
      height: 42px;
      border-radius: 14px;
    }

    .day-score {
      display: grid;
      grid-template-columns: auto 1fr auto;
      gap: 10px;
      align-items: center;
    }

    .day-score strong { font-size: .9rem; }
    .day-score span { color: var(--muted); font-size: .78rem; }

    .streak-layout {
      display: grid;
      grid-template-columns: minmax(0, 1.1fr) minmax(280px, .9fr);
      gap: 14px;
    }

    .streak-goal {
      display: grid;
      gap: 14px;
      align-content: center;
      text-align: center;
    }

    .week-dots {
      display: grid;
      grid-template-columns: repeat(7, minmax(0, 1fr));
      gap: 10px;
      align-items: start;
    }

    .week-dot {
      display: grid;
      gap: 8px;
      justify-items: center;
      color: var(--muted);
      font-size: .76rem;
      font-weight: 850;
    }

    .week-dot i {
      width: 44px;
      height: 44px;
      border-radius: 999px;
      border: 1px solid var(--line);
      background: rgba(255,255,255,.04);
      display: grid;
      place-items: center;
      font-style: normal;
      color: var(--text);
    }

    .week-dot.done i {
      border-color: rgba(54,211,153,.42);
      background: rgba(54,211,153,.12);
      color: #8ff0c9;
    }

    .line-chart {
      height: 190px;
      border-radius: 12px;
      border: 1px solid var(--line);
      background:
        linear-gradient(rgba(255,255,255,.05) 1px, transparent 1px) 0 0 / 100% 25%,
        linear-gradient(90deg, rgba(255,255,255,.04) 1px, transparent 1px) 0 0 / 14.2% 100%;
      position: relative;
      overflow: hidden;
    }

    .line-chart svg { width: 100%; height: 100%; display: block; }

    body.streak-view #genericSection {
      padding: 0;
      border: 0;
      background: transparent;
      box-shadow: none;
    }

    body.streak-view #genericSection > .panel-title {
      display: none;
    }

    body.streak-view #genericContent {
      display: block;
    }

    .racha-page {
      width: 100%;
      margin: 0 auto;
      border: 1px solid var(--line);
      border-radius: 10px;
      padding: clamp(18px, 2.6vw, 30px) clamp(18px, 3.6vw, 48px) 26px;
      background:
        linear-gradient(135deg, rgba(3, 10, 23, .72), rgba(8, 12, 31, .86)),
        rgba(3, 10, 23, .35);
      box-shadow: var(--shadow);
    }

    .racha-header {
      display: flex;
      align-items: center;
      gap: 16px;
      margin-bottom: 26px;
    }

    .racha-logo {
      width: 46px;
      height: 46px;
      display: grid;
      place-items: center;
      color: var(--cyan);
      filter: drop-shadow(0 0 12px rgba(51, 224, 223, .42));
    }

    .racha-logo .ico {
      width: 42px;
      height: 42px;
      border-radius: 14px;
    }

    .racha-header h1 {
      margin: 0;
      font-size: clamp(2.05rem, 3vw, 3.2rem);
      line-height: 1;
      letter-spacing: 0;
    }

    .racha-header p {
      margin: 8px 0 0;
      color: var(--muted);
      font-size: 1rem;
    }

    .racha-hero {
      position: relative;
      overflow: hidden;
      display: grid;
      grid-template-columns: minmax(0, 1fr) 320px;
      gap: 40px;
      min-height: 230px;
      padding: clamp(28px, 3vw, 46px);
      border-radius: 22px;
      border: 1px solid rgba(97, 122, 220, .32);
      background:
        linear-gradient(110deg, rgba(14, 37, 63, .96), rgba(18, 28, 67, .96), rgba(56, 38, 115, .70));
      box-shadow: inset 0 1px 0 rgba(255,255,255,.06);
      margin-bottom: 18px;
    }

    .racha-hero-left {
      display: flex;
      align-items: center;
      gap: clamp(24px, 3vw, 40px);
      min-width: 0;
    }

    .racha-hero-icon {
      width: 120px;
      height: 120px;
      border-radius: 30px;
      display: grid;
      place-items: center;
      background: linear-gradient(145deg, rgba(22, 48, 84, .95), rgba(16, 29, 55, .95));
      border: 1px solid rgba(80, 151, 255, .23);
      box-shadow: inset 0 0 38px rgba(48, 132, 255, .08);
      position: relative;
      flex: 0 0 auto;
    }

    .racha-hero-icon .ico {
      width: 58px;
      height: 58px;
      border-radius: 18px;
    }

    .racha-hero-icon .mini {
      position: absolute;
      right: 23px;
      bottom: 24px;
      width: 30px;
      height: 30px;
      border-radius: 10px;
    }

    .racha-copy {
      min-width: 0;
    }

    .racha-eyebrow {
      color: var(--cyan);
      font-weight: 900;
      letter-spacing: 0;
      font-size: 1rem;
      text-transform: uppercase;
      margin-bottom: 4px;
    }

    .racha-number {
      font-size: clamp(4.5rem, 7vw, 7.3rem);
      line-height: .95;
      font-weight: 950;
      color: var(--cyan);
      text-shadow: 0 0 32px rgba(51, 224, 223, .30);
      letter-spacing: 0;
      margin-bottom: 10px;
    }

    .racha-copy strong {
      display: block;
      margin-bottom: 6px;
      font-size: 1.15rem;
    }

    .racha-copy p {
      margin: 0;
      color: #b8c6dd;
      font-size: 1.05rem;
      line-height: 1.42;
    }

    .racha-hero-right {
      display: grid;
      place-items: center;
      border-left: 1px solid rgba(255,255,255,.12);
    }

    .racha-ring {
      width: 175px;
      height: 175px;
      border-radius: 50%;
      display: grid;
      place-items: center;
      background:
        radial-gradient(circle at center, rgba(15, 20, 55, .96) 58%, transparent 59%),
        conic-gradient(var(--blue) var(--p), rgba(255,255,255,.12) 0);
      position: relative;
      box-shadow: 0 0 45px rgba(93, 86, 255, .18);
    }

    .racha-ring::before {
      content: "";
      position: absolute;
      top: 8px;
      width: 14px;
      height: 14px;
      border-radius: 50%;
      background: var(--blue);
      box-shadow: 0 0 18px var(--blue);
    }

    .racha-ring-content {
      text-align: center;
    }

    .racha-ring-content b {
      display: block;
      font-size: 2.5rem;
      line-height: 1;
    }

    .racha-ring-content span {
      display: block;
      margin-top: 10px;
      color: #bec9dd;
    }

    .racha-stats {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: 18px;
      margin-bottom: 18px;
    }

    .racha-stat-card {
      min-height: 112px;
      display: flex;
      align-items: center;
      gap: 22px;
      padding: 22px;
      border-radius: 14px;
      background: linear-gradient(145deg, rgba(19, 34, 55, .94), rgba(17, 29, 50, .86));
      border: 1px solid var(--line);
      box-shadow: inset 0 1px 0 rgba(255,255,255,.04);
    }

    .racha-stat-icon {
      width: 68px;
      height: 68px;
      border-radius: 17px;
      display: grid;
      place-items: center;
      border: 1px solid currentColor;
      background: rgba(255,255,255,.04);
      flex: 0 0 auto;
    }

    .racha-stat-icon .ico {
      width: 34px;
      height: 34px;
      border-radius: 11px;
    }

    .racha-stat-number {
      font-size: 2.1rem;
      font-weight: 900;
      line-height: 1;
      margin-bottom: 6px;
    }

    .racha-stat-label {
      color: var(--muted);
      font-size: .95rem;
      line-height: 1.2;
    }

    .racha-green { color: #42d77d; }
    .racha-purple { color: var(--violet); }
    .racha-blue { color: var(--blue); }
    .racha-orange { color: #ff9b3d; }
    .racha-cyan { color: var(--cyan); }

    .racha-bottom-grid {
      display: grid;
      grid-template-columns: minmax(0, 1.2fr) minmax(300px, .65fr) minmax(340px, 1fr);
      gap: 18px;
      align-items: stretch;
    }

    .racha-panel {
      background: linear-gradient(145deg, rgba(15, 29, 50, .94), rgba(15, 25, 45, .88));
      border: 1px solid var(--line);
      border-radius: 14px;
      padding: 24px;
      box-shadow: inset 0 1px 0 rgba(255,255,255,.04);
    }

    .racha-panel-header {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: 12px;
      margin-bottom: 22px;
    }

    .racha-panel-title {
      display: flex;
      align-items: center;
      gap: 10px;
      font-size: 1.2rem;
      font-weight: 900;
    }

    .racha-panel-title .ico {
      width: 28px;
      height: 28px;
      border-radius: 10px;
    }

    .racha-see-all {
      min-height: auto;
      padding: 0;
      border: 0;
      background: transparent;
      color: #4f91ff;
      font-weight: 850;
      font-size: .95rem;
      display: inline-flex;
      align-items: center;
      gap: 4px;
    }

    .racha-achievements {
      display: grid;
      grid-template-columns: repeat(4, minmax(0, 1fr));
      gap: 16px;
    }

    .racha-achievement {
      position: relative;
      min-height: 238px;
      padding: 20px 14px 16px;
      border-radius: 10px;
      background: rgba(13, 25, 45, .70);
      border: 1px solid rgba(132, 158, 205, .16);
      text-align: center;
      overflow: hidden;
      display: grid;
      justify-items: center;
      align-content: start;
    }

    .racha-achievement.active {
      border-color: rgba(51, 224, 223, .62);
      background:
        linear-gradient(145deg, rgba(13, 35, 52, .92), rgba(13, 25, 45, .82));
      box-shadow: 0 0 26px rgba(51, 224, 223, .08);
    }

    .racha-achievement.locked {
      opacity: .62;
    }

    .racha-lock {
      position: absolute;
      right: 12px;
      top: 12px;
      width: 16px;
      height: 16px;
      border: 2px solid #93a4bd;
      border-radius: 4px;
      opacity: .9;
    }

    .racha-lock::before {
      content: "";
      position: absolute;
      left: 2px;
      top: -9px;
      width: 8px;
      height: 8px;
      border: 2px solid #93a4bd;
      border-bottom: 0;
      border-radius: 8px 8px 0 0;
    }

    .racha-achievement.active .racha-lock {
      border-color: var(--cyan);
    }

    .racha-achievement.active .racha-lock::before {
      border-color: var(--cyan);
    }

    .racha-ach-icon {
      width: 78px;
      height: 78px;
      border-radius: 50%;
      display: grid;
      place-items: center;
      margin: 0 auto 16px;
      border: 1px solid currentColor;
      background: rgba(255,255,255,.04);
      box-shadow: 0 0 30px rgba(255,255,255,.04);
    }

    .racha-ach-icon .ico {
      width: 38px;
      height: 38px;
      border-radius: 13px;
    }

    .racha-achievement h3 {
      margin: 0 0 10px;
      font-size: 1rem;
      line-height: 1.12;
    }

    .racha-achievement p {
      margin: 0;
      color: #aebbd0;
      font-size: .88rem;
      line-height: 1.25;
      min-height: 42px;
    }

    .racha-progress-text {
      display: block;
      margin-top: 16px;
      font-weight: 950;
      color: currentColor;
    }

    .racha-goal-card {
      text-align: center;
      display: flex;
      flex-direction: column;
      justify-content: center;
      min-height: 320px;
    }

    .racha-goal-card .racha-panel-title {
      justify-content: flex-start;
      margin-bottom: 18px;
    }

    .racha-goal-illustration {
      width: 106px;
      height: 106px;
      border-radius: 50%;
      display: grid;
      place-items: center;
      margin: 4px auto 24px;
      color: #e7f8ff;
      background: rgba(51, 224, 223, .06);
      border: 1px solid rgba(51, 224, 223, .16);
      box-shadow: 0 0 48px rgba(51, 224, 223, .08);
      position: relative;
    }

    .racha-goal-illustration .ico {
      width: 54px;
      height: 54px;
      border-radius: 18px;
    }

    .racha-goal-card h2 {
      font-size: 1.25rem;
      margin: 0 0 10px;
    }

    .racha-goal-card p {
      color: #aebbd0;
      line-height: 1.45;
      margin: 0 0 24px;
    }

    .racha-cta {
      border: 0;
      cursor: pointer;
      color: white;
      font-weight: 900;
      font-size: 1rem;
      padding: 14px 24px;
      border-radius: 8px;
      background: linear-gradient(90deg, #24c7df, #9a39f4);
      box-shadow: 0 14px 30px rgba(91, 84, 255, .22);
      display: inline-flex;
      align-items: center;
      justify-content: center;
      gap: 10px;
      transition: transform .2s ease, filter .2s ease;
    }

    .racha-cta .ico {
      width: 24px;
      height: 24px;
      border-radius: 8px;
    }

    .racha-cta:hover {
      transform: translateY(-2px);
      filter: brightness(1.08);
    }

    .racha-weekly {
      min-height: 320px;
    }

    .racha-week-days {
      display: grid;
      grid-template-columns: repeat(7, minmax(0, 1fr));
      gap: 10px;
      text-align: center;
      margin: 28px 0;
    }

    .racha-day span {
      color: #aebbd0;
      font-size: .78rem;
      font-weight: 800;
      display: block;
      margin-bottom: 15px;
    }

    .racha-circle {
      width: 48px;
      height: 48px;
      border-radius: 50%;
      margin: auto;
      border: 1px solid rgba(165, 185, 220, .22);
      background:
        radial-gradient(circle at center, rgba(15, 25, 45, .95) 57%, transparent 58%),
        conic-gradient(var(--cyan) var(--p), rgba(255,255,255,.05) 0);
    }

    .racha-day b {
      display: block;
      font-size: .95rem;
      margin-top: 14px;
    }

    .racha-weekly-note {
      margin-top: 32px;
      padding: 18px 20px;
      border-radius: 10px;
      border: 1px solid rgba(165, 185, 220, .14);
      background: rgba(255,255,255,.035);
      display: flex;
      align-items: center;
      gap: 18px;
    }

    .racha-weekly-note .ico {
      width: 34px;
      height: 34px;
      border-radius: 12px;
      flex: 0 0 auto;
    }

    .racha-weekly-note strong {
      display: block;
      margin-bottom: 4px;
    }

    .racha-weekly-note p {
      margin: 0;
      color: var(--muted);
      font-size: .94rem;
    }

    .racha-footer {
      display: flex;
      justify-content: center;
      align-items: center;
      gap: 10px;
      color: var(--muted);
      margin-top: 26px;
      font-size: .95rem;
    }

    .racha-footer .ico {
      width: 22px;
      height: 22px;
      border-radius: 8px;
    }

    @media (max-width: 1320px) {
      .racha-bottom-grid {
        grid-template-columns: 1fr;
      }
    }

    @media (max-width: 1180px) {
      .racha-hero {
        grid-template-columns: 1fr;
      }

      .racha-hero-right {
        border-left: 0;
        border-top: 1px solid rgba(255,255,255,.10);
        padding-top: 30px;
      }

      .racha-stats {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }
    }

    @media (max-width: 760px) {
      .racha-page {
        padding: 18px;
      }

      .racha-hero {
        padding: 24px;
      }

      .racha-hero-left {
        flex-direction: column;
        align-items: flex-start;
        gap: 22px;
      }

      .racha-stats,
      .racha-achievements {
        grid-template-columns: 1fr;
      }

      .racha-week-days {
        grid-template-columns: repeat(4, minmax(0, 1fr));
      }
    }

    .modal-backdrop {
      position: fixed;
      inset: 0;
      display: none;
      place-items: center;
      padding: 18px;
      background: rgba(2, 6, 12, .72);
      backdrop-filter: blur(14px);
      z-index: 50;
    }

    .modal-backdrop.open { display: grid; }

    .setup-modal {
      width: min(1120px, 100%);
      max-height: min(880px, calc(100vh - 28px));
      overflow: auto;
      display: grid;
      grid-template-columns: minmax(0, .9fr) minmax(340px, 1fr);
      border: 1px solid rgba(148, 163, 184, .24);
      border-radius: 18px;
      background: rgba(10, 19, 33, .98);
      box-shadow: var(--shadow);
    }

    .setup-visual {
      min-height: 560px;
      padding: 34px;
      background:
        linear-gradient(90deg, rgba(7,16,29,.94), rgba(7,16,29,.42)),
        url("/assets/register-bg.png") center / cover;
      border-right: 1px solid var(--line);
    }

    .setup-visual h2 {
      margin: 44px 0 12px;
      max-width: 430px;
      font-size: clamp(2rem, 4vw, 3.6rem);
      line-height: 1;
    }

    .setup-visual h2 span {
      background: linear-gradient(135deg, var(--cyan), var(--violet));
      -webkit-background-clip: text;
      color: transparent;
    }

    .setup-visual p {
      max-width: 420px;
      color: #cbd5e1;
      line-height: 1.55;
    }

    .setup-form {
      padding: 26px;
    }

    .setup-form h2 {
      margin: 0 0 8px;
    }

    .setup-form p {
      color: var(--muted);
      line-height: 1.45;
    }

    .avatar-picker {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: 10px;
      margin-top: 10px;
    }

    .avatar-choice {
      min-height: 92px;
      display: grid;
      grid-template-columns: 54px 1fr;
      gap: 10px;
      align-items: center;
      padding: 10px;
      border: 1px solid var(--line);
      border-radius: 12px;
      background: rgba(255,255,255,.05);
      color: var(--text);
    }

    .avatar-choice.active {
      border-color: var(--cyan);
      box-shadow: 0 0 0 2px rgba(51,224,223,.14);
    }

    .avatar-choice img {
      width: 54px;
      height: 54px;
      border-radius: 999px;
      object-fit: cover;
    }

    .day-picker {
      display: grid;
      grid-template-columns: repeat(7, minmax(0, 1fr));
      gap: 6px;
    }

    .day-picker button {
      min-height: 36px;
      padding: 0 8px;
      background: rgba(255,255,255,.06);
      color: var(--muted);
      border: 1px solid var(--line);
    }

    .day-picker button.active {
      color: #06111f;
      background: linear-gradient(135deg, var(--cyan), var(--violet));
    }

    .soon {
      opacity: .75;
      cursor: not-allowed;
    }

    .zero-state {
      min-height: 120px;
      display: grid;
      place-items: center;
      border: 1px dashed rgba(148,163,184,.3);
      border-radius: 12px;
      color: var(--muted);
      text-align: center;
      padding: 14px;
      background: rgba(255,255,255,.03);
    }

    .console, .code {
      max-height: 470px;
      overflow: auto;
      white-space: pre-wrap;
      padding: 12px;
      border-radius: 12px;
      background: #050b14;
      border: 1px solid var(--line);
      color: #dbeafe;
      font-family: Consolas, "Cascadia Mono", monospace;
      font-size: .83rem;
      line-height: 1.45;
    }

    .routine-text,
    .routine-detail {
      margin-top: 12px;
      padding: 14px;
      border-radius: 12px;
      border: 1px solid rgba(51, 224, 223, .18);
      background: linear-gradient(180deg, rgba(51, 224, 223, .075), rgba(148, 163, 184, .045));
      color: #dce9fb;
      line-height: 1.5;
      white-space: pre-wrap;
    }

    .routine-text {
      max-height: 360px;
      overflow: auto;
    }

    .routine-detail {
      display: grid;
      gap: 10px;
    }

    .routine-detail b {
      color: var(--cyan);
    }

    .routine-detail ul {
      margin: 0;
      padding-left: 18px;
      color: #bed0e9;
    }

    .routine-detail li + li {
      margin-top: 4px;
    }

    .chat-box {
      display: grid;
      gap: 10px;
      max-height: 520px;
      overflow: auto;
      padding: 4px;
    }

    .message {
      max-width: min(760px, 92%);
      padding: 12px 14px;
      border: 1px solid var(--line);
      border-radius: 14px;
      background: rgba(255,255,255,.06);
      color: var(--text);
      line-height: 1.45;
      white-space: pre-wrap;
    }

    .message.user {
      justify-self: end;
      background: rgba(51,224,223,.12);
      border-color: rgba(51,224,223,.28);
    }

    .message.assistant {
      justify-self: start;
    }

    .floating-chat {
      position: fixed;
      right: 22px;
      bottom: 22px;
      z-index: 20;
      width: 58px;
      height: 58px;
      min-height: 58px;
      padding: 0;
      border-radius: 999px;
      display: grid;
      place-items: center;
      border: 1px solid rgba(51, 224, 223, .48);
      background: linear-gradient(135deg, var(--cyan), var(--violet));
      box-shadow: 0 18px 42px rgba(0, 0, 0, .35);
      color: #04111f;
      font-size: 1.35rem;
    }

    .floating-chat::before {
      content: "✦";
      font-weight: 900;
    }

    .floating-chat:hover {
      transform: translateY(-1px);
    }

    .auth-tabs { display: grid; grid-template-columns: 1fr 1fr; gap: 8px; margin-bottom: 8px; }
    .auth-tabs button.active { outline: 2px solid rgba(51,224,223,.34); }

    .hidden { display: none !important; }

    .admin-only { display: none !important; }
    body.admin-session .admin-only { display: grid !important; }
    body.admin-session .nav button:not(.admin-only),
    body.admin-session #streakButton,
    body.admin-session #floatingChatButton {
      display: none !important;
    }
    body.admin-session .nav {
      grid-template-columns: 1fr;
    }
    .admin-user-strip {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
      gap: 10px;
      margin-top: 12px;
    }
    .admin-user-pill {
      border: 1px solid var(--line);
      border-radius: 12px;
      padding: 10px 12px;
      background: rgba(255,255,255,.04);
      color: var(--muted);
      line-height: 1.35;
    }
    .admin-user-pill strong {
      display: block;
      color: var(--text);
    }
    body.locked-session #dashboardSection { display: none !important; }

    @media (max-width: 1180px) {
      .app-frame { grid-template-columns: 1fr; }
      .sidebar { position: static; }
      .nav { grid-template-columns: repeat(3, 1fr); }
      .grid, .forms { grid-template-columns: 1fr; }
      .meal-row, .progress-grid, .today-dishes, .recipe-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); }
      .today-hero { grid-template-columns: 1fr; }
    }

    @media (max-width: 760px) {
      .app-frame { width: 100%; min-height: 100vh; margin: 0; border-radius: 0; }
      .topbar { align-items: stretch; flex-direction: column; }
      .top-actions { justify-content: stretch; }
      .top-actions button, .profile { width: 100%; }
      .nav, .meal-row, .progress-grid, .today-dishes, .recipe-grid, .grid-2, .form-actions, .macro { grid-template-columns: 1fr; }
      .recipe-card.expanded { grid-column: span 1; }
      .ring { margin: 0 auto; }
      .setup-modal { grid-template-columns: 1fr; }
      .setup-visual { min-height: 320px; border-right: 0; border-bottom: 1px solid var(--line); }
    }
  </style>
</head>
<body>
  <div class="app-frame">
    <aside class="sidebar">
      <div class="brand"><span class="brand-icon"></span><span>NutriMotion</span></div>
      <nav class="nav" aria-label="Apartados">
        <button class="active" data-section="dashboard"><span class="ico ico-dashboard"></span>Dashboard</button>
        <button data-section="recetas"><span class="ico ico-recipes"></span>Recetas</button>
        <button data-section="compras"><span class="ico ico-shop"></span>Lista de compra</button>
        <button data-section="entreno"><span class="ico ico-training"></span>Entrenamientos</button>
        <button data-section="progreso"><span class="ico ico-progress"></span>Progreso</button>
        <button class="admin-only" data-section="admin"><span class="ico ico-admin"></span>Admin</button>
      </nav>
    </aside>

    <main class="main">
      <header class="topbar">
        <div class="top-actions">
          <button class="secondary" id="streakButton"><span class="ico ico-streak"></span>Racha</button>
          <button class="secondary" id="authButton">Login / Registro</button>
          <div class="profile" id="profileButton" role="button" tabindex="0">
            <img class="avatar" id="avatar" src="/assets/profile/default-man.png" alt="Perfil">
            <div><strong id="welcomeName">Hola, Invitado</strong><span id="welcomeRole">Modo cliente sin cuenta</span></div>
          </div>
        </div>
      </header>

      <section class="page">
        <section class="grid" id="dashboardSection">
          <div class="cards">
            <article class="panel today-focus">
              <div class="today-hero">
                <div class="today-summary">
                  <div>
                    <span class="pill" id="todayDayPill">Hoy</span>
                    <h2 id="todayFocusTitle">Platillos del día</h2>
                    <p id="todayFocusText">Platillos generados con tu perfil.</p>
                  </div>
                  <div class="chips" id="todayFocusChips"></div>
                </div>
                <article class="card routine-card">
                  <div class="panel-title"><div><h2>Resumen nutricional</h2><p id="kcalLabel">0 kcal consumidas hoy</p></div></div>
                  <div class="macro">
                    <div class="ring"><strong id="kcalRing">0<small>kcal</small></strong></div>
                    <div class="macro-list">
                      <div class="macro-item"><strong>Proteínas <span id="proteinValue">0 g</span></strong><div class="track"><span id="proteinTrack" style="--w:0%;--c:var(--pink)"></span></div></div>
                      <div class="macro-item"><strong>Carbohidratos <span id="carbValue">0 g</span></strong><div class="track"><span id="carbTrack" style="--w:0%;--c:var(--cyan)"></span></div></div>
                      <div class="macro-item"><strong>Grasas <span id="fatValue">0 g</span></strong><div class="track"><span id="fatTrack" style="--w:0%;--c:var(--yellow)"></span></div></div>
                      <div class="macro-item"><strong>Fibra <span id="fiberValue">0 g</span></strong><div class="track"><span id="fiberTrack" style="--w:0%;--c:var(--violet)"></span></div></div>
                    </div>
                  </div>
                </article>
              </div>
              <div class="today-dishes" id="todayDishRow"></div>
              <div class="estimate-note" id="estimatedKcalNote"></div>
              <div class="today-dishes exercise-dishes" id="todayExerciseRow"></div>
            </article>
          </div>
        </section>

        <div class="hidden" aria-hidden="true">
          <select id="demo"></select>
          <input id="nombre">
          <select id="objetivo"><option>volumen</option><option>bajar peso</option><option>resistencia</option><option>salud</option></select>
          <select id="nivel"><option>principiante</option><option>intermedio</option><option>avanzado</option></select>
          <select id="dieta"><option>normal</option><option>vegetariana</option></select>
          <select id="lugar"><option>casa</option><option>gimnasio</option><option>parque</option></select>
          <input id="minutos" type="number">
          <input id="edad" type="number">
          <select id="equipo"><option>sin equipo</option><option>mancuernas</option><option>maquinas</option><option>barra</option></select>
          <input id="lesion" type="checkbox">
          <button id="evaluar" type="button"></button>
          <button id="limpiar" type="button"></button>
        </div>

        <section class="panel hidden" id="genericSection">
          <div class="panel-title"><div><h2 id="genericTitle">Apartado</h2><p id="genericSubtitle"></p></div></div>
          <div id="genericContent" class="cards"></div>
        </section>

        <section class="panel hidden" id="chatSection">
          <div class="panel-title">
            <div><h2>Chat inteligente</h2><p>Pregunta por comidas, recetas, lista de compra, plan o entrenamiento. El chat usa tus datos guardados.</p></div>
            <button class="secondary" id="clearChat">Limpiar chat</button>
          </div>
          <div class="chat-box" id="chatBox"></div>
          <div class="form-actions">
            <input id="chatInput" placeholder="Ejemplo: Buenos días, ¿qué puedo comer hoy? Dame una receta rápida.">
            <button id="sendChat">Enviar</button>
          </div>
        </section>

        <section class="panel hidden" id="adminSection">
          <div class="panel-title">
            <div><h2>Panel de administrador</h2><p>Estadísticas, usuarios, consumo de IA y consola asistida por ChatGPT.</p></div>
            <div><button class="secondary" id="openConsole">Actualizar panel</button></div>
          </div>
          <div class="progress-grid">
            <div class="card stat"><strong id="aUsuarios">0</strong><span>Usuarios registrados</span></div>
            <div class="card stat"><strong id="aAdmins">0</strong><span>Administradores</span></div>
            <div class="card stat"><strong id="aSesiones">0</strong><span>Sesiones activas</span></div>
            <div class="card stat"><strong id="aTokens">0</strong><span>Tokens estimados</span></div>
            <div class="card stat"><strong id="aPlatillos">0</strong><span>Platillos generados</span></div>
            <div class="card stat"><strong id="aConsumidos">0</strong><span>Platillos consumidos</span></div>
            <div class="card stat"><strong id="aRutinas">0</strong><span>Ejercicios hechos</span></div>
            <div class="card stat"><strong id="aIa">0</strong><span>Consultas IA</span></div>
          </div>
          <div id="adminUsers" class="admin-user-strip"></div>
          <div class="console" id="consoleBox">Inicia sesión como admin para abrir la consola.</div>
          <div class="form-actions">
            <input id="adminCommand" placeholder="Ejemplo: dame la rutina de hoy de usuario_demo, cambia su teléfono, lista usuarios">
            <button id="runAdminCommand" class="secondary">Enviar a consola</button>
          </div>
        </section>

        <section class="panel hidden" id="aiSection">
          <div class="panel-title"><div><h2>Guía personalizada</h2><p>Te ayuda a ajustar alimentos, compras, rutina y recuperación.</p></div><button class="secondary" id="askAi">Generar sugerencia</button></div>
          <div class="code" id="aiOutput">La guía está lista para ayudarte a ajustar tu plan.</div>
        </section>
      </section>
    </main>
  </div>

  <button class="floating-chat" id="floatingChatButton" aria-label="Abrir chat inteligente"></button>

  <div class="modal-backdrop" id="setupModal">
    <section class="setup-modal" role="dialog" aria-modal="true" aria-labelledby="setupTitle">
      <div class="setup-visual">
        <div class="brand"><span class="brand-icon"></span><span>NutriMotion</span></div>
        <h2 id="setupTitle">Bienvenido, <span>comencemos.</span></h2>
        <p id="setupIntro">Crea tu perfil para recibir un plan personalizado de comidas, rutina semanal, compras y seguimiento.</p>
      </div>
      <div class="setup-form">
        <h2 id="setupStepTitle">Vamos a configurar tu plan</h2>
        <p id="setupText">Te ayudamos a elegir deporte, objetivo, rutina y preferencias.</p>
        <div id="setupRegister">
          <label for="modalName">Nombre</label><input id="modalName" placeholder="Tu nombre">
          <label for="modalUser">Usuario</label><input id="modalUser" placeholder="usuario">
          <label for="modalEmail">Correo</label><input id="modalEmail" type="email" placeholder="correo@ejemplo.com">
          <label for="modalPhone">Número</label><input id="modalPhone" type="tel" placeholder="Teléfono">
          <label for="modalPass">Contraseña</label><input id="modalPass" type="password" placeholder="clave-segura">
          <div class="grid-2">
            <button class="secondary soon" id="modalGoogle">Continuar con Google</button>
            <button class="secondary soon" id="modalApple">Continuar con Apple</button>
          </div>
          <div class="form-actions"><button id="modalRegister">Crear cuenta y seguir</button><button class="secondary" id="showLogin">Ya tengo cuenta</button></div>
        </div>
        <div id="setupLogin" class="hidden">
          <label for="loginUser">Usuario</label><input id="loginUser" value="usuario_demo">
          <label for="loginPass">Contraseña</label><input id="loginPass" type="password" placeholder="clave-segura">
          <div class="form-actions"><button id="loginBtn">Iniciar sesión</button><button class="secondary" id="showRegister">Crear cuenta</button></div>
        </div>
        <div id="setupProfile" class="hidden">
          <div class="avatar-picker">
            <button class="avatar-choice active" data-avatar="man"><img src="/assets/profile/default-man.png" alt=""><span>Hombre por defecto</span></button>
            <button class="avatar-choice" data-avatar="woman"><img src="/assets/profile/default-woman.png" alt=""><span>Mujer por defecto</span></button>
          </div>
          <div class="grid-2">
            <div><label for="setupSport">Deporte principal</label><select id="setupSport"><option>gimnasio</option><option>running</option><option>ciclismo</option></select></div>
            <div><label for="setupWeight">Peso actual</label><input id="setupWeight" type="number" value="72" min="35" max="180"></div>
          </div>
          <div class="grid-2">
            <div><label for="setupFrequency">Días por semana</label><input id="setupFrequency" type="number" value="3" min="0" max="7"></div>
            <div><label for="setupRun">¿Corrió hoy?</label><select id="setupRun"><option value="no">No</option><option value="si">Sí</option></select></div>
          </div>
          <label>Días que entrenas</label>
          <div class="day-picker" id="setupDays">
            <button type="button" data-day="lunes">Lun</button>
            <button type="button" data-day="martes">Mar</button>
            <button type="button" data-day="miércoles">Mié</button>
            <button type="button" data-day="jueves">Jue</button>
            <button type="button" data-day="viernes">Vie</button>
            <button type="button" data-day="sábado">Sáb</button>
            <button type="button" data-day="domingo">Dom</button>
          </div>
          <div class="grid-2">
            <div><label for="setupKm">Kilómetros de hoy</label><input id="setupKm" type="number" value="0" min="0" max="80" step="0.1"></div>
            <div><label for="setupPreference">Preferencia</label><select id="setupPreference"><option>comida rápida y saludable</option><option>alto en proteína</option><option>sin cocinar mucho</option><option>vegetariano</option></select></div>
          </div>
          <div class="grid-2">
            <div><label for="setupBreakfast">¿Ya desayunaste?</label><select id="setupBreakfast"><option value="no">No</option><option value="si">Sí</option></select></div>
            <div><label for="setupLunch">¿Ya comiste?</label><select id="setupLunch"><option value="no">No</option><option value="si">Sí</option></select></div>
          </div>
          <div class="grid-2">
            <div><label for="setupMinutes">Tiempo por sesión</label><input id="setupMinutes" type="number" value="45" min="10" max="180"></div>
            <div><label for="setupAge">Edad</label><input id="setupAge" type="number" value="25" min="12" max="90"></div>
          </div>
          <label for="setupGoal">Objetivo de seguimiento</label>
          <select id="setupGoal"><option>volumen</option><option>bajar peso</option><option>resistencia</option><option>salud</option></select>
          <div class="form-actions"><button id="saveSetup">Guardar configuración</button><button class="secondary" id="setupAskAi">Pedir ayuda</button></div>
        </div>
        <p id="setupMessage" style="color:var(--muted);line-height:1.45"></p>
      </div>
    </section>
  </div>

  <script>
    // REGLA DEL PROYECTO: prohibido localStorage/sessionStorage. Todo estado persistente va directo a MariaDB.
    let usuarios = [];
    let reglas = [];
    let resultado = null;
    let section = "dashboard";
    let session = null;
    let profileCache = null;
    let activeAvatar = "man";
    let smartSections = {};
    let shoppingCheckedCache = {};
    const AI_TIMEOUT_MS = 60000;
    const RECIPE_TIMEOUT_MS = 60000;
    const DISH_TIMEOUT_MS = 25000;
    const EXERCISE_TIMEOUT_MS = 45000;
    const WORKOUT_DETAIL_VERSION = "detalle-v2";
    let chatHistory = [];
    let adminConsoleHistory = [];
    let mealLogs = [];
    let exerciseLogs = [];
    let generatedWorkoutHistory = [];
    let generatedMealHistory = [];
    let recipeMealHistory = [];
    let recipeHistory = [];
    let openedRecipeKey = "";
    let loadingRecipeKey = "";
    let openedShoppingKey = "";
    let loadingShoppingKey = "";
    let recipeErrors = {};
    let shoppingErrors = {};
    let generatedDishSyncKeys = new Set();
    let generatedWorkoutSyncKeys = new Set();
    let streakData = null;
    let streakLoading = false;
    let sessionExpired = false;
    let sendingChat = false;
    let currentDateMarker = "";
    const $ = (id) => document.getElementById(id);
    const campos = ["nombre", "objetivo", "nivel", "dieta", "lugar", "minutos", "equipo", "edad"];

    async function iniciar() {
      currentDateMarker = localDateId();
      usuarios = await fetch("/api/usuarios").then(r => r.json());
      reglas = await fetch("/api/reglas").then(r => r.json());
      $("demo").innerHTML = usuarios.map(u => `<option value="${escapeHtml(u.nombre)}">${escapeHtml(u.nombre)}</option>`).join("");
      wireEvents();
      await loadProfileFromDatabase();
      if (session) {
        await loadAppStateFromDatabase();
      }
      pintarSesion();
      if (!session) {
        renderEmptyDashboard();
        openSetup("register");
      } else if (session.rol === "admin") {
        $("setupModal").classList.remove("open");
        document.body.classList.remove("locked-session");
        showSection("admin");
        return;
      } else {
        if (!getProfile()?.configured) {
          renderEmptyDashboard();
          openSetup("profile");
        } else {
          applyProfileToForm();
          await evaluar(false);
        }
      }
      showSection("dashboard");
    }

    function wireEvents() {
      document.querySelectorAll(".nav button").forEach(btn => btn.addEventListener("click", () => showSection(btn.dataset.section)));
      document.querySelectorAll("[data-section-jump]").forEach(btn => btn.addEventListener("click", () => showSection(btn.dataset.sectionJump)));
      $("demo").addEventListener("change", cargarDemo);
      $("evaluar").addEventListener("click", () => evaluar(true));
      $("limpiar").addEventListener("click", limpiar);
      $("authButton")?.addEventListener("click", () => {
        if (session?.rol === "admin") {
          logout();
          return;
        }
        openSetup(session ? "profile" : "register");
      });
      $("streakButton")?.addEventListener("click", () => showSection("racha"));
      $("profileButton")?.addEventListener("click", () => showSection("perfil"));
      $("profileButton")?.addEventListener("keydown", event => {
        if (event.key === "Enter" || event.key === " ") showSection("perfil");
      });
      $("floatingChatButton").addEventListener("click", () => showSection("chat"));
      $("loginBtn").addEventListener("click", login);
      $("openConsole").addEventListener("click", abrirConsola);
      $("runAdminCommand").addEventListener("click", runAdminCommand);
      $("adminCommand").addEventListener("keydown", event => {
        if (event.key === "Enter") runAdminCommand();
      });
      $("askAi").addEventListener("click", pedirIa);
      $("sendChat").addEventListener("click", sendChat);
      $("chatInput").addEventListener("keydown", event => {
        if (event.key === "Enter") sendChat();
      });
      $("clearChat").addEventListener("click", () => {
        chatHistory = [];
        saveAppState("chatHistory", chatHistory);
        renderChat();
      });
      $("modalGoogle").addEventListener("click", proximamente);
      $("modalApple").addEventListener("click", proximamente);
      $("modalRegister").addEventListener("click", modalRegister);
      $("showLogin").addEventListener("click", () => openSetup("login"));
      $("showRegister").addEventListener("click", () => openSetup("register"));
      $("saveSetup").addEventListener("click", guardarSetup);
      $("setupAskAi").addEventListener("click", pedirIaSetup);
      document.querySelectorAll("#setupDays button").forEach(btn => btn.addEventListener("click", () => btn.classList.toggle("active")));
      document.querySelectorAll(".avatar-choice").forEach(btn => btn.addEventListener("click", () => {
        activeAvatar = btn.dataset.avatar;
        document.querySelectorAll(".avatar-choice").forEach(item => item.classList.toggle("active", item === btn));
      }));
      window.addEventListener("focus", refreshIfDateChanged);
      document.addEventListener("visibilitychange", () => {
        if (!document.hidden) refreshIfDateChanged();
      });
    }

    function showSection(name) {
      if (session?.rol === "admin" && name !== "admin") {
        name = "admin";
      }
      if (session?.rol !== "admin" && session && !getProfile()?.configured && name !== "dashboard") {
        renderEmptyDashboard();
        openSetup("profile");
        return;
      }
      section = name;
      document.body.classList.toggle("streak-view", name === "racha");
      ["dashboardSection", "genericSection", "adminSection", "aiSection", "chatSection"].forEach(id => $(id).classList.add("hidden"));
      document.querySelectorAll(".nav button").forEach(btn => btn.classList.toggle("active", btn.dataset.section === name));
      if (name === "dashboard") return $("dashboardSection").classList.remove("hidden");
      if (name === "admin" || name === "inferencia") {
        if (session?.rol !== "admin") {
          showSection("dashboard");
          return;
        }
      }
      if (name === "admin") {
        $("adminSection").classList.remove("hidden");
        abrirConsola();
        return;
      }
      if (name === "ia") return $("aiSection").classList.remove("hidden");
      if (name === "chat") {
        $("chatSection").classList.remove("hidden");
        renderChat();
        return;
      }
      $("genericSection").classList.remove("hidden");
      renderGeneric(name);
      bindAssistantButtons();
    }

    function cargarDemo() {
      const usuario = usuarios.find(u => u.nombre === $("demo").value) || usuarios[0];
      campos.forEach(campo => $(campo).value = usuario[campo]);
      $("lesion").checked = usuario.lesion;
    }

    function normalizeSport(value) {
      const sport = normalizeDayName(value);
      if (sport.includes("run") || sport.includes("carrera")) return "running";
      if (sport.includes("cicl") || sport.includes("bici")) return "ciclismo";
      return "gimnasio";
    }

    function defaultPlaceForSport(value) {
      return normalizeSport(value) === "gimnasio" ? "gimnasio" : "parque";
    }

    function defaultEquipmentForSport(value) {
      return normalizeSport(value) === "gimnasio" ? "maquinas" : "sin equipo";
    }

    function applyProfileToForm() {
      const profile = getProfile();
      $("nombre").value = session?.nombre || "Invitado";
      $("objetivo").value = profile?.goal || "salud";
      $("nivel").value = profile?.level || "principiante";
      $("dieta").value = profile?.diet || "normal";
      $("lugar").value = profile?.place || defaultPlaceForSport(profile?.sport);
      $("minutos").value = profile?.minutes || 30;
      $("equipo").value = profile?.equipment || defaultEquipmentForSport(profile?.sport);
      $("edad").value = profile?.age || 25;
      $("lesion").checked = Boolean(profile?.injury);
    }

    function leerUsuario() {
      return {
        nombre: $("nombre").value.trim() || "Invitado",
        objetivo: $("objetivo").value,
        nivel: $("nivel").value,
        dieta: $("dieta").value,
        lesion: $("lesion").checked,
        lugar: $("lugar").value,
        minutos: Number($("minutos").value || 30),
        equipo: $("equipo").value,
        edad: Number($("edad").value || 25)
      };
    }

    async function evaluar(goDashboard = true) {
      resultado = await fetch("/api/recomendar", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(leerUsuario())
      }).then(r => r.json());
      await loadTodayMealLogs();
      await loadExerciseLogs();
      await loadGeneratedWorkoutHistory();
      await loadGeneratedMealHistory();
      await loadRecipeMealHistory();
      await loadGeneratedRecipeHistory();
      renderDashboardData();
      renderMeals();
      if (goDashboard) showSection("dashboard");
    }

    function renderDashboardData() {
      document.body.classList.remove("locked-session");
      const u = resultado.usuario;
      const profile = getProfile();
      const activity = activitySummary();
      const todayKm = activity.todayKm || Number(profile?.kmToday || 0);
      const sport = normalizeSport(profile?.sport);
      const sportBoost = sport === "running" || profile?.ranToday || todayKm > 0 ? 180 + Math.round(todayKm * 18) : sport === "ciclismo" ? 140 : 0;
      const kcal = (u.objetivo === "volumen" ? 2650 : u.objetivo === "bajar peso" ? 2050 : 2350) + sportBoost;
      $("kcalRing").innerHTML = `0<small>kcal</small>`;
      $("kcalLabel").textContent = "0 kcal consumidas hoy";
      $("proteinValue").textContent = "0 g";
      $("carbValue").textContent = "0 g";
      $("fatValue").textContent = "0 g";
      $("fiberValue").textContent = "0 g";
      updateMacroVisualization({ kcal: 0, protein: 0, carbs: 0, fat: 0, fiber: 0 });
      renderTodayFocus();
      renderConsumedNutrition(kcal);
    }

    function renderMeals() {
      return;
    }

    async function loadTodayMealLogs() {
      if (!session) {
        mealLogs = [];
        return;
      }
      try {
        const response = await fetch(`/api/meals/today?date=${localDateId()}`, { headers: authHeaders() });
        mealLogs = response.ok ? await response.json() : [];
      } catch {
        mealLogs = [];
      }
    }

    async function loadExerciseLogs(days = 30) {
      if (!session) {
        exerciseLogs = [];
        return;
      }
      try {
        const response = await fetch(`/api/exercise/logs?date=${localDateId()}&days=${days}`, { headers: authHeaders() });
        exerciseLogs = response.ok ? await response.json() : [];
      } catch {
        exerciseLogs = [];
      }
    }

    async function loadGeneratedWorkoutHistory(days = 1) {
      if (!session) {
        generatedWorkoutHistory = [];
        return;
      }
      try {
        const response = await fetch(`/api/workouts/generated?date=${localDateId()}&days=${days}`, { headers: authHeaders() });
        generatedWorkoutHistory = response.ok ? await response.json() : [];
      } catch {
        generatedWorkoutHistory = [];
      }
    }

    function workoutForDate(date = localDateId()) {
      return generatedWorkoutHistory.find(item => item.date === date);
    }

    function workoutItemsFromJson(savedWorkout) {
      const raw = savedWorkout?.itemsJson || savedWorkout?.items_json || "";
      if (!raw) return [];
      try {
        const parsed = JSON.parse(raw);
        if (!Array.isArray(parsed)) return [];
        return parsed
          .map(item => ({
            type: String(item?.type || item?.tipo || "Ejercicio"),
            title: String(item?.title || item?.titulo || "Ejercicio"),
            detail: String(item?.detail || item?.detalle || "Bloque de la rutina."),
            metric: String(item?.metric || item?.metrica || ""),
            start: String(item?.start || item?.inicio || ""),
            end: String(item?.end || item?.fin || ""),
            duration: Number(item?.duration || item?.duracion || 0),
            aiGuide: item?.aiGuide && typeof item.aiGuide === "object" ? item.aiGuide : null,
            aiDetailVersion: String(item?.aiDetailVersion || "")
          }))
          .filter(item => item.title && item.detail);
      } catch {
        return [];
      }
    }

    function workoutItemForSave(item) {
      return {
        type: item.type || "Ejercicio",
        title: item.title || "Ejercicio",
        detail: item.detail || "Bloque de la rutina.",
        metric: item.metric || "",
        start: item.start || "",
        end: item.end || "",
        duration: Number(item.duration || 0),
        aiGuide: item.aiGuide || null,
        aiDetailVersion: item.aiDetailVersion || ""
      };
    }

    function currentWorkoutPlan(date = localDateId()) {
      const basePlan = recipeWorkoutPlan();
      const activity = activitySummary();
      const profile = normalizeProfile(getProfile());
      const timing = workoutTimingForPlan(basePlan, profile, activity);
      const scheduledItems = scheduleWorkoutItems(basePlan.items, timing.start);
      const savedWorkout = workoutForDate(date);
      const savedItems = workoutItemsFromJson(savedWorkout);
      const useSaved = savedWorkoutMatchesPlan(savedWorkout, basePlan);
      const items = useSaved && savedItems.length ? savedItems : scheduledItems;
      const savedHasAiDetails = workoutDetailsReady(items);
      const plan = {
        ...basePlan,
        date,
        title: useSaved ? (savedWorkout.title || basePlan.title) : basePlan.title,
        intro: useSaved ? (savedWorkout.intro || basePlan.intro) : basePlan.intro,
        sportLabel: useSaved ? (savedWorkout.sportLabel || basePlan.sportLabel) : basePlan.sportLabel,
        dayLabel: useSaved ? (savedWorkout.dayLabel || basePlan.dayLabel) : basePlan.dayLabel,
        mode: useSaved ? (savedWorkout.mode || basePlan.mode) : basePlan.mode,
        minutes: Number(useSaved ? (savedWorkout.minutes || basePlan.minutes) : basePlan.minutes),
        timing,
        items
      };
      plan.routineText = useSaved && savedHasAiDetails && workoutRoutineTextReady(savedWorkout.routineText)
        ? savedWorkout.routineText
        : buildRoutineTextForPlan(plan, items, timing, profile, activity);
      return plan;
    }

    function buildRoutineTextForPlan(plan, items, timing, profile, activity) {
      const header = [
        `Rutina de hoy: ${plan.title}`,
        `Horario recomendado: empieza a las ${timing.start}; ventana ${timing.window}. ${timing.reason}`,
        `Enfoque: ${plan.intro}`,
        `Instrucciones por ejercicio: personalizadas.`,
        `Perfil usado: ${normalizeSport(profile?.sport)} · ${profile?.level || "principiante"} · ${plan.minutes} min · objetivo ${profile?.goal || "salud"}.`,
        `Actividad reciente: ${activity.todayKm.toFixed(1)} km hoy y ${activity.weekKm.toFixed(1)} km en la semana.`
      ];
      const blocks = items.map((item, index) => {
        const detail = workoutGuidePlainText(item);
        return `${index + 1}. ${item.title} (${item.type || "Ejercicio"})\n   Horario: ${item.start || "--"} - ${item.end || "--"} · Meta: ${item.metric || `${plan.minutes} min`}\n   ${item.detail}\n   ${detail}`;
      });
      const close = plan.mode === "día libre"
        ? "Nota: hoy queda como movimiento opcional. Si aparece cansancio o dolor, haz solo movilidad suave."
        : "Nota: cuida técnica, deja 1 o 2 repeticiones en reserva y termina con hidratación.";
      return `${header.join("\n")}\n\nEjercicios:\n${blocks.join("\n\n")}\n\n${close}`;
    }

    function workoutRoutineTextReady(text) {
      return String(text || "").includes("Instrucciones por ejercicio: personalizadas.");
    }

    function normalizeWorkoutGuide(value) {
      if (!value || typeof value !== "object") return null;
      const steps = Array.isArray(value.steps)
        ? value.steps.map(item => String(item || "").trim()).filter(Boolean).slice(0, 5)
        : [];
      return {
        guideTitle: String(value.guideTitle || value.title || "Cómo hacerlo bien").trim().slice(0, 80),
        steps,
        breathing: String(value.breathing || "").trim().slice(0, 160),
        rest: String(value.rest || "").trim().slice(0, 160),
        watchout: String(value.watchout || "").trim().slice(0, 180),
        adjustment: String(value.adjustment || "").trim().slice(0, 180)
      };
    }

    function workoutGuideReady(item) {
      const guide = normalizeWorkoutGuide(item?.aiGuide);
      return item?.aiDetailVersion === WORKOUT_DETAIL_VERSION && guide && guide.steps.length >= 2;
    }

    function workoutDetailsReady(items) {
      return Array.isArray(items) && items.length > 0 && items.every(workoutGuideReady);
    }

    function workoutGuidePlainText(item) {
      const guide = normalizeWorkoutGuide(item?.aiGuide);
      if (!workoutGuideReady(item) || !guide) {
        return "Instrucciones específicas pendientes de generar.";
      }
      const extras = [
        guide.breathing ? `Respiración/ritmo: ${guide.breathing}` : "",
        guide.rest ? `Descanso: ${guide.rest}` : "",
        guide.watchout ? `Cuida: ${guide.watchout}` : "",
        guide.adjustment ? `Ajuste: ${guide.adjustment}` : ""
      ].filter(Boolean);
      return `${guide.guideTitle}: ${guide.steps.join(" ")} ${extras.join(" ")}`.trim();
    }

    function renderWorkoutGuide(item) {
      const guide = normalizeWorkoutGuide(item?.aiGuide);
      if (!workoutGuideReady(item) || !guide) {
        return `
          <div class="routine-detail">
            <b>Generando instrucciones específicas...</b>
            <ul><li>La app está preparando una explicación propia para este ejercicio.</li></ul>
          </div>`;
      }
      const extras = [
        guide.breathing ? `<li><strong>Respiración/ritmo:</strong> ${escapeHtml(guide.breathing)}</li>` : "",
        guide.rest ? `<li><strong>Descanso:</strong> ${escapeHtml(guide.rest)}</li>` : "",
        guide.watchout ? `<li><strong>Cuida:</strong> ${escapeHtml(guide.watchout)}</li>` : "",
        guide.adjustment ? `<li><strong>Ajuste:</strong> ${escapeHtml(guide.adjustment)}</li>` : ""
      ].filter(Boolean).join("");
      return `
        <div class="routine-detail">
          <b>${escapeHtml(guide.guideTitle)}</b>
          <ul>
            ${guide.steps.map(step => `<li>${escapeHtml(step)}</li>`).join("")}
            ${extras}
          </ul>
        </div>`;
    }

    function workoutSyncKey(plan) {
      return [
        plan.date || localDateId(),
        dishSignature(plan.title || ""),
        plan.mode || "",
        WORKOUT_DETAIL_VERSION,
        plan.items.map(item => `${dishSignature(item.title)}:${item.metric || ""}:${item.start || ""}:${item.aiDetailVersion || ""}`).join("|")
      ].join(":");
    }

    function parseWorkoutDetailsResponse(text, plan) {
      const clean = String(text || "").replace(/```(?:json)?/gi, "").replace(/```/g, "").trim();
      const jsonText = clean.match(/\{[\s\S]*\}/)?.[0] || clean.match(/\[[\s\S]*\]/)?.[0] || "";
      if (!jsonText) throw new Error("La IA no devolvió instrucciones en JSON.");
      let parsed;
      try {
        parsed = JSON.parse(jsonText);
      } catch {
        throw new Error("La IA devolvió instrucciones con formato inválido.");
      }
      const list = Array.isArray(parsed) ? parsed : Array.isArray(parsed.items) ? parsed.items : [];
      if (list.length < plan.items.length) {
        throw new Error("La IA devolvió instrucciones incompletas.");
      }
      return plan.items.map((item, index) => {
        const guide = normalizeWorkoutGuide(list[index]);
        if (!guide || guide.steps.length < 2) {
          throw new Error(`Faltan instrucciones para ${item.title}.`);
        }
        return guide;
      });
    }

    async function enrichWorkoutPlanWithAi(plan) {
      if (!resultado) {
        applyProfileToForm();
        await evaluar(false);
      }
      const profile = normalizeProfile(getProfile());
      const activity = activitySummary();
      const recommendations = [
        `Genera instrucciones especificas por ejercicio para la rutina de hoy.`,
        `Fecha=${plan.date}; rutina=${plan.title}; modo=${plan.mode}; deporte=${profile.sport}; objetivo=${profile.goal}; nivel=${profile.level}; edad=${profile.age}; peso=${profile.weight} kg; lesion=${profile.injury ? "si" : "no"}.`,
        `Lugar=${profile.place}; equipo=${profile.equipment}; minutos=${plan.minutes}; km_hoy=${activity.todayKm.toFixed(1)}; km_semana=${activity.weekKm.toFixed(1)}.`,
        `Horario recomendado=${plan.timing?.start || ""}; ventana=${plan.timing?.window || ""}.`,
        "Ejercicios en orden:",
        ...plan.items.map((item, index) => `${index + 1}. titulo=${item.title}; tipo=${item.type || "Ejercicio"}; detalle=${item.detail}; meta=${item.metric || ""}; horario=${item.start || ""}-${item.end || ""}.`)
      ];
      const data = await requestWorkoutDetailsPlan({ usuario: resultado.usuario, recomendaciones: recommendations }, EXERCISE_TIMEOUT_MS);
      const guides = parseWorkoutDetailsResponse(data.texto, plan);
      const items = plan.items.map((item, index) => ({
        ...item,
        aiGuide: guides[index],
        aiDetailVersion: WORKOUT_DETAIL_VERSION
      }));
      const enriched = { ...plan, items };
      enriched.routineText = buildRoutineTextForPlan(enriched, items, plan.timing || workoutTimingForPlan(enriched, profile, activity), profile, activity);
      return enriched;
    }

    async function saveGeneratedWorkoutState(plan) {
      if (!session || session.rol === "admin") return false;
      try {
        const response = await fetch("/api/workouts/generated", {
          method: "POST",
          headers: authHeaders({ "Content-Type": "application/json" }),
          body: JSON.stringify({
            date: plan.date || localDateId(),
            title: plan.title,
            intro: plan.intro,
            sportLabel: plan.sportLabel,
            dayLabel: plan.dayLabel,
            mode: plan.mode,
            minutes: plan.minutes,
            routineText: plan.routineText,
            itemsJson: JSON.stringify(plan.items.map(workoutItemForSave))
          })
        });
        const data = await response.json().catch(() => null);
        if (!response.ok) return false;
        if (Array.isArray(data)) {
          const dates = new Set(data.map(item => item.date));
          generatedWorkoutHistory = [
            ...data,
            ...generatedWorkoutHistory.filter(item => !dates.has(item.date))
          ];
        }
        return true;
      } catch {
        return false;
      }
    }

    async function ensureTodayWorkoutSaved(plan = currentWorkoutPlan()) {
      if (!session || session.rol === "admin" || !getProfile()?.configured) return false;
      const savedWorkout = workoutForDate(plan.date);
      const savedItems = workoutItemsFromJson(savedWorkout);
      if (savedWorkoutMatchesPlan(savedWorkout, plan) && savedItems.length && workoutDetailsReady(savedItems) && workoutRoutineTextReady(savedWorkout?.routineText)) {
        return true;
      }
      const syncKey = workoutSyncKey(plan);
      if (generatedWorkoutSyncKeys.has(syncKey)) return false;
      generatedWorkoutSyncKeys.add(syncKey);
      try {
        let planToSave = plan;
        if (!workoutDetailsReady(planToSave.items)) {
          planToSave = await enrichWorkoutPlanWithAi(planToSave);
        }
        const saved = await saveGeneratedWorkoutState(planToSave);
        if (!saved) generatedWorkoutSyncKeys.delete(syncKey);
        if (saved && section === "entreno") {
          $("genericContent").innerHTML = renderTrainingSection();
          bindTrainingButtons();
        }
        return saved;
      } catch {
        generatedWorkoutSyncKeys.delete(syncKey);
        return false;
      }
    }

    async function loadGeneratedMealHistory() {
      if (!session) {
        generatedMealHistory = [];
        return;
      }
      try {
        const response = await fetch(`/api/meals/generated?date=${localDateId()}&days=30`, { headers: authHeaders() });
        generatedMealHistory = response.ok ? await response.json() : [];
      } catch {
        generatedMealHistory = [];
      }
    }

    async function loadRecipeMealHistory() {
      if (!session) {
        recipeMealHistory = [];
        return;
      }
      try {
        const response = await fetch(`/api/meals/generated?date=${localDateId()}&days=1`, { headers: authHeaders() });
        recipeMealHistory = response.ok ? await response.json() : [];
      } catch {
        recipeMealHistory = [];
      }
    }

    async function loadGeneratedRecipeHistory() {
      if (!session) {
        recipeHistory = [];
        return;
      }
      try {
        const response = await fetch(`/api/recipes/generated?date=${localDateId()}&days=30`, { headers: authHeaders() });
        recipeHistory = response.ok ? await response.json() : [];
      } catch {
        recipeHistory = [];
      }
    }

    function generatedEntryToDish(item) {
      return {
        date: item.date,
        key: item.mealKey,
        time: item.label,
        name: item.name,
        detail: item.detail,
        kcal: Number(item.kcal || 0),
        protein: Number(item.protein || 0),
        carbs: Number(item.carbs || 0),
        fat: Number(item.fat || 0),
        recipe: normalizeAiText(item.recipe || ""),
        tag: item.tag || "balance",
        shoppingList: normalizeAiText(item.shoppingList || ""),
        aiEstimated: true
      };
    }

    function normalizeAiText(text) {
      let clean = String(text || "")
        .replace(/\r\n/g, "\n")
        .replace(/\r/g, "\n")
        .replace(/\\n/g, "\n")
        .trim();
      if (!clean) return "";

      const headings = "(Receta|Ingredientes(?:\\s+para\\s+comprar)?|Preparaci[oó]n|Preparacion|Nota\\s+nutricional|Prote[ií]na|Carbohidratos|Verduras(?:\\s+y\\s+fruta)?|Fruta|Extras|L[aá]cteos|Granos|Cereales|Condimentos)";
      clean = clean
        .replace(new RegExp(`(${headings})\\s*:\\s*n(?=\\s*[-•*]|\\s*[A-ZÁÉÍÓÚÑ0-9])`, "gi"), "$1:\n")
        .replace(/n(?=\s*[-•*]\s*)/g, "\n")
        .replace(new RegExp(`n(?=\\s*${headings}\\s*:)`, "gi"), "\n")
        .replace(/[ \t]+\n/g, "\n")
        .replace(/\n{3,}/g, "\n\n")
        .trim();

      return clean;
    }

    function renderRecipeText(text) {
      return `<div class="recipe-text">${escapeHtml(normalizeAiText(text))}</div>`;
    }

    function recipeTitleFromText(text, fallback = "Receta generada") {
      const clean = normalizeAiText(text);
      const recipeLine = clean.split("\n").map(line => line.trim()).find(line => /^receta\s*[:\-]/i.test(line));
      const title = recipeLine
        ? recipeLine.replace(/^receta\s*[:\-]\s*/i, "")
        : clean.split("\n").map(line => line.replace(/^#+\s*/, "").trim()).find(Boolean);
      return String(title || fallback).slice(0, 120);
    }

    async function saveGeneratedRecipeEntry({ date = localDateId(), mealKey = "", mealLabel = "", title = "", text = "", source = "receta" }) {
      if (!session || !String(text || "").trim()) return false;
      try {
        const response = await fetch("/api/recipes/generated", {
          method: "POST",
          headers: authHeaders({ "Content-Type": "application/json" }),
          body: JSON.stringify({
            date,
            mealKey,
            mealLabel,
            title: title || recipeTitleFromText(text),
            text,
            source
          })
        });
        if (response.ok) {
          recipeHistory = await response.json();
          return true;
        }
      } catch {
      }
      return false;
    }

    function generatedMealOverridesForDate(date = localDateId()) {
      return generatedMealHistory
        .filter(item => item.date === date)
        .reduce((map, item) => {
          map[item.mealKey] = generatedEntryToDish(item);
          return map;
        }, {});
    }

    function dashboardDishesForDate(date = localDateId()) {
      if (!resultado) return [];
      const profile = getProfile();
      const dbOverrides = generatedMealOverridesForDate(date);
      return buildDailyDishes(resultado.usuario, profile).map(dish => ({
        ...dish,
        date,
        ...(dbOverrides[dish.key] || {})
      }));
    }

    function generatedDishSyncKey(dish) {
      return [
        dish.date || localDateId(),
        dish.key,
        dishSignature(dish.name || ""),
        Number(dish.kcal || 0),
        Number(dish.protein || 0),
        Number(dish.carbs || 0),
        Number(dish.fat || 0),
        Boolean(String(dish.recipe || "").trim())
      ].join(":");
    }

    async function syncDashboardDishesToDatabase(dishes = dashboardDishesForDate()) {
      if (!session) return;
      const ready = dishes.filter(dish => dishNutritionReady(dish) && dish?.name && Number(dish.kcal || 0) > 0);
      for (const dish of ready) {
        const syncKey = generatedDishSyncKey(dish);
        if (generatedDishSyncKeys.has(syncKey)) continue;
        generatedDishSyncKeys.add(syncKey);
        const saved = await saveGeneratedDishState({ ...dish, date: dish.date || localDateId() });
        if (!saved) generatedDishSyncKeys.delete(syncKey);
      }
    }

    async function saveGeneratedDishState(dish) {
      if (!session) return false;
      try {
        const response = await fetch("/api/meals/generated", {
          method: "POST",
          headers: authHeaders({ "Content-Type": "application/json" }),
          body: JSON.stringify({
            date: dish.date || localDateId(),
            mealKey: dish.key,
            label: dish.time,
            name: dish.name,
            detail: dish.detail,
            kcal: dish.kcal,
            protein: dish.protein,
            carbs: dish.carbs,
            fat: dish.fat,
            recipe: normalizeAiText(dish.recipe || ""),
            tag: dish.tag || "",
            shoppingList: normalizeAiText(dish.shoppingList || "")
          })
        });
        if (response.ok) {
          generatedMealHistory = await response.json();
          if ((dish.date || localDateId()) === localDateId()) {
            await loadRecipeMealHistory();
          }
          streakData = null;
          return true;
        }
      } catch {
      }
      return false;
    }

    function mealLogFor(key) {
      return mealLogs.find(item => item.mealKey === key);
    }

    function consumedMeals() {
      return mealLogs.filter(item => item.consumed);
    }

    function mealContextText() {
      const eaten = consumedMeals();
      if (!eaten.length) return "Platillos consumidos hoy: ninguno.";
      return `Platillos consumidos hoy:\n${eaten.map(item => `- ${item.label}: ${item.name} (${item.kcal} kcal, ${item.protein}P/${item.carbs}C/${item.fat}G)`).join("\n")}`;
    }

    function hasConsumedMeal(key) {
      return Boolean(mealLogFor(key)?.consumed);
    }

    async function markProfileMealDone(key) {
      if (!["desayuno", "comida"].includes(key)) return;
      const profile = normalizeProfile(getProfile());
      if (key === "desayuno") profile.breakfastDone = true;
      if (key === "comida") profile.lunchDone = true;
      saveProfile(profile);
      if (session) {
        try {
          await saveProfileToDatabase(profile);
        } catch {
        }
      }
    }

    function updateMacroVisualization(totals, estimatedKcal = 0) {
      const goals = {
        protein: Math.max(1, Math.round(estimatedKcal * 0.24 / 4) || 130),
        carbs: Math.max(1, Math.round(estimatedKcal * 0.46 / 4) || 240),
        fat: Math.max(1, Math.round(estimatedKcal * 0.30 / 9) || 70),
        fiber: 30
      };
      const percent = (value, goal) => `${Math.min(100, Math.round((Number(value || 0) / goal) * 100))}%`;
      $("proteinTrack").style.setProperty("--w", percent(totals.protein, goals.protein));
      $("carbTrack").style.setProperty("--w", percent(totals.carbs, goals.carbs));
      $("fatTrack").style.setProperty("--w", percent(totals.fat, goals.fat));
      $("fiberTrack").style.setProperty("--w", percent(totals.fiber, goals.fiber));

      const macroCalories = (Number(totals.protein || 0) * 4) + (Number(totals.carbs || 0) * 4) + (Number(totals.fat || 0) * 9);
      if (!macroCalories) {
        $("kcalRing").style.background = "conic-gradient(rgba(255,255,255,.08) 0 100%)";
        return;
      }
      const proteinEnd = Math.round((Number(totals.protein || 0) * 4 / macroCalories) * 100);
      const carbEnd = proteinEnd + Math.round((Number(totals.carbs || 0) * 4 / macroCalories) * 100);
      const fatEnd = Math.min(100, carbEnd + Math.round((Number(totals.fat || 0) * 9 / macroCalories) * 100));
      $("kcalRing").style.background = `conic-gradient(var(--pink) 0 ${proteinEnd}%, var(--cyan) ${proteinEnd}% ${carbEnd}%, var(--yellow) ${carbEnd}% ${fatEnd}%, var(--violet) ${fatEnd}% 100%)`;
    }

    function renderConsumedNutrition(targetKcal) {
      const eaten = consumedMeals();
      if (!eaten.length) {
        $("kcalRing").innerHTML = `0<small>kcal</small>`;
        $("kcalLabel").textContent = "0 kcal consumidas hoy";
        $("proteinValue").textContent = "0 g";
        $("carbValue").textContent = "0 g";
        $("fatValue").textContent = "0 g";
        $("fiberValue").textContent = "0 g";
        updateMacroVisualization({ kcal: 0, protein: 0, carbs: 0, fat: 0, fiber: 0 }, targetKcal);
        return;
      }

      const totals = eaten.reduce((sum, item) => ({
        kcal: sum.kcal + Number(item.kcal || 0),
        protein: sum.protein + Number(item.protein || 0),
        carbs: sum.carbs + Number(item.carbs || 0),
        fat: sum.fat + Number(item.fat || 0),
        fiber: sum.fiber + Math.max(2, Math.round(Number(item.carbs || 0) * 0.12))
      }), { kcal: 0, protein: 0, carbs: 0, fat: 0, fiber: 0 });

      $("kcalRing").innerHTML = `${totals.kcal}<small>kcal</small>`;
      $("kcalLabel").textContent = `${totals.kcal} kcal consumidas hoy`;
      $("proteinValue").textContent = `${totals.protein} g`;
      $("carbValue").textContent = `${totals.carbs} g`;
      $("fatValue").textContent = `${totals.fat} g`;
      $("fiberValue").textContent = `${totals.fiber} g`;
      updateMacroVisualization(totals, targetKcal);
    }

    async function saveMealState(dish, consumed) {
      if (!session) {
        openSetup("login");
        showMealToast("Inicia sesión para guardar", "Después de entrar, el platillo queda en tu cuenta.");
        return false;
      }
      try {
        const response = await fetch("/api/meals/log", {
          method: "POST",
          headers: authHeaders({ "Content-Type": "application/json" }),
          body: JSON.stringify({
            date: localDateId(),
            mealKey: dish.key,
            label: dish.time,
            name: dish.name,
            kcal: dish.kcal,
            protein: dish.protein,
            carbs: dish.carbs,
            fat: dish.fat,
            consumed,
            recipe: dish.recipe
          })
        });
        if (response.ok) {
          mealLogs = await response.json();
          streakData = null;
          return true;
        }
        if (response.status === 401) {
          openSetup("login");
          showMealToast("Sesión requerida", "Inicia sesión para guardar tus calorías consumidas.");
        } else {
          showMealToast("No se guardó el platillo", `Intenta de nuevo. Error ${response.status}.`);
        }
      } catch (error) {
        showMealToast("No se pudo conectar", error.message || "Intenta de nuevo en unos segundos.");
      }
      return false;
    }

    async function logMealConsumed(dish) {
      if (hasConsumedMeal(dish.key)) {
        showMealToast("Ya está guardado", `${dish.name} ya cuenta en tu resumen de hoy.`);
        renderTodayFocus();
        return;
      }
      if (await saveMealState(dish, true)) {
        await markProfileMealDone(dish.key);
        showMealToast("Platillo consumido", `${dish.name} sumó ${dish.kcal} kcal al resumen.`);
        renderDashboardData();
      } else {
        renderTodayFocus();
      }
    }

    function showMealToast(title, detail) {
      return;
    }

    async function showDishRecipe(dish) {
      if (hasConsumedMeal(dish.key)) {
        openedRecipeKey = "";
        loadingRecipeKey = "";
        return;
      }
      const openKey = recipeOpenKey(dish);
      if (dish.recipe && openedRecipeKey === openKey) {
        openedRecipeKey = "";
        if (section === "recetas") {
          $("genericContent").innerHTML = renderRecipesSection();
          bindRecipesSection();
          bindAssistantButtons();
        }
        return;
      }

      let recipeText = dish.recipe;
      let generatedNow = false;
      if (!recipeText) {
        if (!resultado) {
          applyProfileToForm();
          await evaluar(false);
        }
        loadingRecipeKey = openKey;
        recipeText = "Generando receta...";
        smartSections.recetas = {
          activa: false,
          estado: "Consultando...",
          texto: recipeText,
          dayLabel: currentDayLabel(),
          timeLabel: dish.time
        };
        saveSmartSections();
        showSection("recetas");
        try {
          const profile = getProfile();
          const recommendations = [
            `Genera receta completa para: ${dish.name}.`,
            `Momento: ${dish.time}; kcal=${dish.kcal}; objetivo=${resultado.usuario.objetivo}; dieta=${resultado.usuario.dieta}; preferencia=${profile?.preference || "normal"}.`,
            "Incluye ingredientes con cantidades caseras, preparación clara, nota nutricional e ingredientes para comprar."
          ];
          const data = await requestFullRecipePlan({ usuario: resultado.usuario, recomendaciones: recommendations }, RECIPE_TIMEOUT_MS);
          recipeText = normalizeAiText(data.texto);
          generatedNow = true;
          delete recipeErrors[openKey];
        } catch (error) {
          recipeText = error.message || "No se pudo generar la receta.";
          recipeErrors[openKey] = recipeText;
        }
      }
      loadingRecipeKey = "";
      smartSections.recetas = {
        activa: true,
        estado: "Receta sugerida desde el plan del día.",
        texto: recipeText,
        dayLabel: currentDayLabel(),
        timeLabel: dish.time
      };
      if (generatedNow) {
        dish.recipe = recipeText;
        await saveGeneratedDishState(dish);
        await loadRecipeMealHistory();
        await saveGeneratedRecipeEntry({
          date: dish.date || localDateId(),
          mealKey: dish.key,
          mealLabel: dish.time,
          title: recipeTitleFromText(recipeText, dish.name),
          text: recipeText,
          source: "platillo"
        });
      }
      openedRecipeKey = openKey;
      saveSmartSections();
      showSection("recetas");
    }

    async function showDishShoppingList(dish) {
      if (hasConsumedMeal(dish.key)) {
        openedShoppingKey = "";
        loadingShoppingKey = "";
        return;
      }
      const openKey = recipeOpenKey(dish);
      if (dish.shoppingList && openedShoppingKey === openKey) {
        openedShoppingKey = "";
        if (section === "compras") {
          $("genericContent").innerHTML = renderShoppingSection();
          bindShoppingSection();
          bindAssistantButtons();
        }
        return;
      }

      let shoppingText = dish.shoppingList;
      let generatedNow = false;
      if (!shoppingText) {
        if (!resultado) {
          applyProfileToForm();
          await evaluar(false);
        }
        loadingShoppingKey = openKey;
        showSection("compras");
        try {
          const profile = getProfile();
          const recommendations = [
            `Genera lista de compra SOLO para este platillo: ${dish.name}.`,
            `Detalle del platillo: ${dish.detail}.`,
            `Momento: ${dish.time}; kcal=${dish.kcal}; objetivo=${resultado.usuario.objetivo}; dieta=${resultado.usuario.dieta}; preferencia=${profile?.preference || "normal"}.`,
            "Incluye cantidades caseras suficientes para 1 porcion. No incluyas preparacion ni receta."
          ];
          const data = await requestShoppingPlan({ usuario: resultado.usuario, recomendaciones: recommendations }, RECIPE_TIMEOUT_MS);
          shoppingText = normalizeAiText(data.texto);
          generatedNow = true;
          delete shoppingErrors[openKey];
        } catch (error) {
          shoppingText = error.message || "No se pudo generar la lista de compra.";
          shoppingErrors[openKey] = shoppingText;
        }
      }
      loadingShoppingKey = "";
      if (generatedNow) {
        dish.shoppingList = shoppingText;
        await saveGeneratedDishState(dish);
        await loadRecipeMealHistory();
      }
      openedShoppingKey = openKey;
      showSection("compras");
    }

    function renderEmptyDashboard() {
      document.body.classList.add("locked-session");
      resultado = null;
      if ($("planSubtitle")) $("planSubtitle").textContent = "0 kcal · crea una cuenta para configurar";
      $("kcalRing").innerHTML = `0<small>kcal</small>`;
      $("kcalLabel").textContent = "0 kcal hasta configurar";
      $("proteinValue").textContent = "0 g";
      $("carbValue").textContent = "0 g";
      $("fatValue").textContent = "0 g";
      $("fiberValue").textContent = "0 g";
      if ($("mealRow")) $("mealRow").innerHTML = '<div class="zero-state" style="grid-column:1/-1">Tu plan aparecerá aquí después de configurar el perfil.</div>';
      $("todayDayPill").textContent = currentDayLabel();
      $("todayFocusTitle").textContent = "Configura tus platillos";
      $("todayFocusText").textContent = "Cuando guardes tu perfil aparecerán desayuno, comida, cena y lunch dulce.";
      $("todayFocusChips").innerHTML = '<span class="chip">Pendiente</span><span class="chip">4 tiempos</span>';
      $("todayDishRow").innerHTML = ["Desayuno", "Comida", "Cena", "Lunch dulce"].map(label => `<article class="dish-card"><span>${label}</span><h3>Por generar</h3><p>Guarda tu perfil para recibir una opción personalizada.</p></article>`).join("");
      $("estimatedKcalNote").innerHTML = '<div class="note-icon">kcal</div><div><strong>Meta diaria pendiente</strong><span>Completa la primera configuración para calcular una referencia. El resumen de arriba contará solo lo consumido.</span></div><b>-- kcal</b>';
      $("todayExerciseRow").innerHTML = ["Rutina", "Movimiento", "Cardio", "Movilidad"].map(label => `<article class="dish-card exercise-card"><span>${label}</span><h3>Por configurar</h3><p>Guarda tu perfil para mostrar ejercicios del día.</p></article>`).join("");
      updateMacroVisualization({ kcal: 0, protein: 0, carbs: 0, fat: 0, fiber: 0 });
    }

    function renderTodayFocus() {
      if (!resultado) return;
      const profile = getProfile();
      const u = resultado.usuario;
      const dayLabel = currentDayLabel();
      const activity = activitySummary();
      const dishes = dashboardDishesForDate(localDateId());
      const date = localDateId();
      const isGeneratingDishes = String(smartSections.dailyDishAiLoading || "").startsWith(`${localDateId()}:`);
      const missingDishes = dishes.filter(dish => !dishNutritionReady(dish) && !hasConsumedMeal(dish.key));

      $("todayDayPill").textContent = "Hoy";
      $("todayFocusTitle").textContent = `Hoy es ${dayLabel}`;
      $("todayFocusText").textContent = `${date} · ${activity.todayKm.toFixed(1)} km registrados · objetivo ${u.objetivo}.`;
      $("todayFocusChips").innerHTML = [
        `${normalizeSport(profile?.sport || "gimnasio")}`,
        `${u.objetivo}`,
        "3 comidas + lunch",
        todayTrainingStatus(profile).isSelected ? "día de entrenamiento" : "día libre"
      ].map(item => `<span class="chip">${escapeHtml(item)}</span>`).join("");
      const estimatedKcal = calculateEstimatedKcal(u, profile, activity);
      $("estimatedKcalNote").innerHTML = isGeneratingDishes || missingDishes.length
        ? `<div class="note-icon">...</div><div><strong>Generando ${escapeHtml(missingDishes[0]?.time?.toLowerCase() || "platillos")}</strong><span>Seguimos intentando hasta recibir una respuesta válida.</span></div><b>${estimatedKcal} kcal</b>`
        : `<div class="note-icon">kcal</div><div><strong>Meta diaria estimada para ${escapeHtml(dayLabel)}</strong><span>Referencia del plan completo. El resumen nutricional cuenta solo platillos marcados como consumidos.</span></div><b>${estimatedKcal} kcal</b>`;
      const visibleDishes = dishes.filter(dish => dishNutritionReady(dish) || hasConsumedMeal(dish.key));
      const emptyDishMessage = missingDishes.length ? `Generando ${missingDishes[0].time.toLowerCase()}...` : "Generando platillos...";
      $("todayDishRow").innerHTML = visibleDishes.length ? visibleDishes.map(dish => {
        const log = mealLogFor(dish.key);
        const consumed = Boolean(log?.consumed);
        const ready = dishNutritionReady(dish);
        return `
        <article class="dish-card ${consumed ? "consumed" : ""}">
          <div>
            <span>${escapeHtml(dish.time)}</span>
            <h3>${escapeHtml(dish.name)}</h3>
            <p>${escapeHtml(dish.detail)}</p>
          </div>
          <div>
            <div class="dish-kcal"><strong>${ready ? dish.kcal : "--"}</strong><span>kcal estimadas del platillo</span></div>
            <div class="chips"><span class="chip">${ready ? `${dish.kcal} kcal · ${escapeHtml(dish.tag)}` : "Generando..."}</span><span class="chip">${ready ? `${dish.protein}P/${dish.carbs}C/${dish.fat}G` : "--P/--C/--G"}</span></div>
            <div style="display:flex;gap:8px;flex-wrap:wrap;margin-top:10px">
              <button class="secondary meal-consumed" data-meal-key="${dish.key}" ${ready && !consumed ? "" : "disabled"}>${consumed ? "Guardado" : ready ? "Lo consumí" : "Calculando..."}</button>
              <button class="secondary meal-recipe" data-meal-key="${dish.key}" ${consumed ? "disabled" : ""}>Receta</button>
              <button class="secondary meal-change" data-meal-key="${dish.key}" ${consumed ? "disabled" : ""}>Cambiar</button>
            </div>
          </div>
        </article>`;
      }).join("") : `<div class="zero-state" style="grid-column:1/-1">${escapeHtml(emptyDishMessage)}</div>`;
      $("todayExerciseRow").innerHTML = renderDashboardExerciseCards();
      bindDishButtons(dishes);
      bindExerciseButtons();
      syncDashboardDishesToDatabase(dishes);
      ensureTodayWorkoutSaved();
      ensureDailyDishesEstimatedByAi(dishes);
    }

    function calculateEstimatedKcal(usuario, profile, activity = activitySummary()) {
      const todayKm = activity.todayKm || Number(profile?.kmToday || 0);
      const sport = normalizeSport(profile?.sport);
      const sportBoost = sport === "running" || profile?.ranToday || todayKm > 0 ? 180 + Math.round(todayKm * 18) : sport === "ciclismo" ? 140 : 0;
      return (usuario.objetivo === "volumen" ? 2650 : usuario.objetivo === "bajar peso" ? 2050 : 2350) + sportBoost;
    }

    function bindDishButtons(dishes) {
      document.querySelectorAll(".meal-consumed").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = dishes.find(item => item.key === button.dataset.mealKey);
          if (!dish) return;
          if (!dishNutritionReady(dish)) {
            showMealToast("Estoy calculando este platillo", "En cuanto termine aparecerá el botón para marcarlo.");
            return;
          }
          button.disabled = true;
          button.textContent = mealLogFor(dish.key)?.consumed ? "Quitando..." : "Guardando...";
          await logMealConsumed(dish);
        });
      });
      document.querySelectorAll(".meal-recipe").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = dishes.find(item => item.key === button.dataset.mealKey);
          if (dish) await showDishRecipe(dish);
        });
      });
      document.querySelectorAll(".meal-change").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = dishes.find(item => item.key === button.dataset.mealKey);
          if (!dish) return;
          const original = button.textContent;
          button.disabled = true;
          button.textContent = "Cambiando...";
          try {
            await changeDishWithAi(dish);
          } catch (error) {
            button.disabled = false;
            button.textContent = original;
            $("estimatedKcalNote").innerHTML = `<div class="note-icon">kcal</div><div><strong>No pude cambiar el platillo ahora</strong><span>${escapeHtml(error.message || "Intenta de nuevo en unos segundos.")}</span></div><b>error</b>`;
          }
        });
      });
    }

    function dailyDishOverrides() {
      return {};
    }

    function dishNutritionReady(dish) {
      return Boolean(dish?.aiEstimated);
    }

    function normalizeMealKey(value) {
      const clean = normalizeDayName(value);
      if (clean.includes("desayuno")) return "desayuno";
      if (clean.includes("comida") || clean.includes("almuerzo")) return "comida";
      if (clean.includes("cena")) return "cena";
      if (clean.includes("lunch") || clean.includes("colacion") || clean.includes("snack")) return "lunch";
      return clean;
    }

    async function ensureDailyDishesEstimatedByAi(dishes) {
      const date = localDateId();
      const pending = dishes.filter(dish => !dishNutritionReady(dish) && !hasConsumedMeal(dish.key));
      if (!pending.length || String(smartSections.dailyDishAiLoading || "").startsWith(`${date}:`)) return;
      smartSections.dailyDishAiLoading = `${date}:inicio`;
      if (smartSections.dailyDishError?.[date]) delete smartSections.dailyDishError[date];
      saveSmartSections();
      $("estimatedKcalNote").innerHTML = '<div class="note-icon">...</div><div><strong>Generando platillos</strong><span>Esperando respuesta.</span></div><b>kcal</b>';

      const profile = getProfile();
      const consumedKeys = consumedMeals().map(item => item.mealKey).join(", ") || "ninguno";
      for (const dish of pending) {
        try {
          smartSections.dailyDishAiLoading = `${date}:${dish.key}`;
          saveSmartSections();
          $("estimatedKcalNote").innerHTML = `<div class="note-icon">...</div><div><strong>Generando ${escapeHtml(dish.time.toLowerCase())}</strong><span>Esperando respuesta.</span></div><b>kcal</b>`;
          const avoidEntries = generatedDishEntriesForAvoid(dish.key);
          const item = await requestGeneratedDish(dish, profile, consumedKeys, avoidEntries);
          const savedDish = {
            ...dish,
            ...item,
            key: dish.key,
            time: dish.time,
            name: item.name || dish.name,
            detail: item.detail || dish.detail,
            kcal: Math.max(80, Number(item.kcal || dish.kcal)),
            protein: Math.max(0, Number(item.protein || dish.protein)),
            carbs: Math.max(0, Number(item.carbs || dish.carbs)),
            fat: Math.max(0, Number(item.fat || dish.fat)),
            recipe: "",
            tag: item.tag || dish.tag,
            aiEstimated: true
          };
          if (smartSections.dailyDishError?.[date]) delete smartSections.dailyDishError[date][dish.key];
          saveSmartSections();
          await saveGeneratedDishState(savedDish);
          renderDashboardData();
        } catch {
        }
      }
      delete smartSections.dailyDishAiLoading;
      saveSmartSections();
      renderDashboardData();
    }

    async function requestGeneratedDish(dish, profile, consumedKeys, avoidEntries = []) {
      let lastError = null;
      let attempt = 0;
      while (true) {
        attempt++;
        const activity = activitySummary();
        const dayStatus = todayTrainingStatus(profile);
        const avoidText = avoidDishText(dish.key);
        const recommendations = [
          `Genera 1 platillo JSON para key=${dish.key}, momento=${dish.time}.`,
          `Perfil: objetivo=${resultado.usuario.objetivo}; nivel=${resultado.usuario.nivel}; dieta=${resultado.usuario.dieta}; preferencia=${profile?.preference || "normal"}; deporte=${normalizeSport(profile?.sport || "gimnasio")}; lugar=${profile?.place || "gimnasio"}; equipo=${profile?.equipment || "sin equipo"}.`,
          `Actividad: hoy=${activity.todayKm.toFixed(1)} km; semana=${activity.weekKm.toFixed(1)} km; hoy entrena=${dayStatus.isSelected ? "si" : "no"}; dias=${profile?.days || "no definido"}; minutos=${profile?.minutes || resultado.usuario.minutos}.`,
          `Ya consumidos hoy: ${consumedKeys}.`,
          `No repitas platillos del dia ni de los ultimos 7 dias. Evita estos nombres: ${avoidText}.`,
          "No uses el mismo ingrediente principal de los evitados: cambia base, proteina y carbohidrato principal.",
          "Debe ser adecuado al momento: desayuno energetico; comida fuerte; cena distinta y mas ligera; lunch dulce saludable.",
          "Ajusta macros al objetivo y deporte: volumen con energia/proteina; bajar peso saciante; running mas carbohidrato; gimnasio mas proteina.",
          "Campos obligatorios: key,name,detail,kcal,protein,carbs,fat,tag.",
          "name max 6 palabras; detail max 12 palabras; tag una palabra.",
          "Responde SOLO el objeto JSON. Primer caracter { y ultimo }. No expliques. No razonamiento."
        ];
        try {
          const data = await requestDishPlan({ usuario: resultado.usuario, recomendaciones: recommendations, compacto: true }, DISH_TIMEOUT_MS);
          const item = parseAiDish(data.texto, dish);
          validateGeneratedDish(item, avoidEntries);
          return item;
        } catch (error) {
          lastError = error;
          $("estimatedKcalNote").innerHTML = `<div class="note-icon">...</div><div><strong>Generando ${escapeHtml(dish.time.toLowerCase())}</strong><span>Reintentando respuesta válida (${attempt}).</span></div><b>kcal</b>`;
          await wait(900);
        }
      }
    }

    function wait(ms) {
      return new Promise(resolve => window.setTimeout(resolve, ms));
    }

    function parseAiDishJsonList(text, sourceDishes) {
      const clean = String(text || "").replaceAll("\r", "").trim();
      const jsonText = clean.match(/\[[\s\S]*\]/)?.[0] || clean.match(/\{[\s\S]*\}/)?.[0] || "";
      if (jsonText) {
        try {
          const value = JSON.parse(jsonText);
          const list = Array.isArray(value) ? value : Array.isArray(value.platillos) ? value.platillos : Object.values(value).flat();
          return list.map(item => ({
            key: normalizeMealKey(item.key || item.mealKey || item.time || item.tiempo || item.label || item.momento || ""),
            name: String(item.name || item.nombre || "").trim(),
            detail: String(item.detail || item.detalle || item.descripcion || "").trim(),
            kcal: Number(item.kcal || item.calorias || item.calories || 0),
            protein: Number(item.protein || item.proteina || 0),
            carbs: Number(item.carbs || item.carbohidratos || 0),
            fat: Number(item.fat || item.grasa || item.grasas || 0),
            tag: normalizeDishTag(item.tag || item.categoria || item.enfoque, ""),
            recipe: ""
          })).filter(item => item.key);
        } catch {
        }
      }
      return sourceDishes.map(dish => parseAiDish(clean, dish));
    }

    function normalizeDishTag(value, fallback = "balance") {
      if (Array.isArray(value)) return String(value[0] || fallback).trim();
      return String(value || fallback).trim();
    }

    function readDishNumber(value, fallback = 0) {
      if (typeof value === "number" && Number.isFinite(value)) return value;
      const match = String(value ?? "").match(/\d+(?:[.,]\d+)?/);
      return match ? Number(match[0].replace(",", ".")) : fallback;
    }

    function dishSignature(value) {
      return normalizeDayName(value)
        .replace(/[^a-z0-9\s]/g, " ")
        .replace(/\b(de|del|la|el|los|las|con|y|en|al|a|un|una|para)\b/g, " ")
        .replace(/\s+/g, " ")
        .trim();
    }

    function generatedDishEntriesForAvoid(currentKey = "") {
      const dbEntries = generatedMealHistory.map(generatedEntryToDish);
      const consumedEntries = consumedMeals().map(item => ({
        key: item.mealKey,
        time: item.label,
        name: item.name,
        detail: "",
        kcal: item.kcal,
        protein: item.protein,
        carbs: item.carbs,
        fat: item.fat,
        tag: "consumido"
      }));
      const seen = new Set();
      return [...dbEntries, ...consumedEntries]
        .filter(item => item?.name && item.key !== currentKey)
        .filter(item => {
          const signature = dishSignature(item.name);
          if (!signature || seen.has(signature)) return false;
          seen.add(signature);
          return true;
        });
    }

    function avoidDishText(currentKey = "") {
      const names = generatedDishEntriesForAvoid(currentKey)
        .map(item => `${item.label || item.time || item.key}: ${item.name}${item.detail ? ` (${item.detail})` : ""}`)
        .slice(0, 18);
      return names.length ? names.join("; ") : "ninguno";
    }

    function isRepeatedDish(dish, avoidEntries = []) {
      const signature = dishSignature(dish?.name || "");
      if (!signature) return false;
      const important = new Set(["avena", "pollo", "arroz", "yogur", "platano", "huevo", "huevos", "atun", "salmon", "pavo", "res", "pasta", "quinoa", "lentejas", "garbanzo", "garbanzos", "tortilla", "tostada", "pan"]);
      const tokens = signature.split(" ").filter(Boolean);
      return avoidEntries.some(item => {
        const other = dishSignature(item?.name || "");
        if (!other) return false;
        if (other === signature || (other.length > 8 && signature.includes(other)) || (signature.length > 8 && other.includes(signature))) return true;
        const otherTokens = other.split(" ").filter(Boolean);
        return tokens.some(token => important.has(token) && otherTokens.includes(token));
      });
    }

    function validateGeneratedDish(dish, avoidEntries = []) {
      if (!dish?.name || /^\s*[\{\[]/.test(dish.name) || dish.name.includes('"key"')) {
        throw new Error("La respuesta del platillo llegó incompleta.");
      }
      if (!dish.detail || dish.detail.includes('"detail"')) {
        throw new Error("La descripción del platillo llegó incompleta.");
      }
      if (!readDishNumber(dish.kcal)) {
        throw new Error("Las calorías del platillo llegaron incompletas.");
      }
      if (isRepeatedDish(dish, avoidEntries)) {
        throw new Error("El platillo se repitió en el día o la semana.");
      }
      return true;
    }

    async function changeDishWithAi(dish) {
      if (!resultado) {
        applyProfileToForm();
        await evaluar(false);
      }
      const profile = getProfile();
      const avoidEntries = generatedDishEntriesForAvoid("");
      const activity = activitySummary();
      const dayStatus = todayTrainingStatus(profile);
      const recommendations = [
        `Cambia este platillo: key=${dish.key}; momento=${dish.time}; actual=${dish.name}.`,
        `Perfil: objetivo=${resultado.usuario.objetivo}; dieta=${resultado.usuario.dieta}; preferencia=${profile?.preference || "normal"}; deporte=${normalizeSport(profile?.sport || "gimnasio")}; lugar=${profile?.place || "gimnasio"}; equipo=${profile?.equipment || "sin equipo"}.`,
        `Actividad: hoy=${activity.todayKm.toFixed(1)} km; semana=${activity.weekKm.toFixed(1)} km; hoy entrena=${dayStatus.isSelected ? "si" : "no"}; dias=${profile?.days || "no definido"}.`,
        `No repitas el actual ni platillos del dia/semana. Evita: ${avoidDishText("")}.`,
        "No uses el mismo ingrediente principal de los evitados: cambia base, proteina y carbohidrato principal.",
        "Debe ser adecuado al momento del dia y al objetivo/deporte del usuario.",
        "Campos: key,name,detail,kcal,protein,carbs,fat,tag. name max 6 palabras; detail max 12 palabras; tag una palabra. Responde solo JSON."
      ];

      const data = await requestDishPlan({ usuario: resultado.usuario, recomendaciones: recommendations, compacto: true }, DISH_TIMEOUT_MS);
      const replacement = parseAiDish(data.texto, dish);
      validateGeneratedDish(replacement, avoidEntries);
      replacement.aiEstimated = true;
      await saveGeneratedDishState(replacement);
      if (mealLogFor(dish.key)?.consumed) {
        await saveMealState(replacement, true);
      }
      renderDashboardData();
    }

    function parseAiDish(text, baseDish) {
      const clean = String(text || "").replaceAll("\r", "").trim();
      const jsonText = clean.match(/\{[\s\S]*\}/)?.[0] || "";
      if (jsonText) {
        try {
          const item = JSON.parse(jsonText);
          const kcal = readDishNumber(item.kcal || item.calorias || item.calories || item.calories_estimated, baseDish.kcal);
          return {
            ...baseDish,
            name: String(item.name || item.nombre || baseDish.name).trim(),
            detail: String(item.detail || item.detalle || item.descripcion || baseDish.detail).trim(),
            kcal,
            protein: readDishNumber(item.protein || item.proteina || item.proteinas, baseDish.protein || 0),
            carbs: readDishNumber(item.carbs || item.carbohidratos || item.carbohidrato, baseDish.carbs || 0),
            fat: readDishNumber(item.fat || item.grasa || item.grasas, baseDish.fat || 0),
            tag: normalizeDishTag(item.tag || item.categoria || item.enfoque, baseDish.tag || "alternativa"),
            recipe: ""
          };
        } catch {
        }
      }
      const field = (...labels) => {
        const labelPattern = labels.join("|");
        const stop = "NOMBRE|PLATILLO|DETALLE|DESCRIPCION|DESCRIPCIÓN|KCAL|CALORIAS|CALORÍAS|PROTEINA|PROTEÍNA|CARBS|CARBOHIDRATOS|GRASA|GRASAS|RECETA";
        const match = clean.match(new RegExp(`(?:^|\\n)\\s*(?:${labelPattern})\\s*[:\\-]\\s*([\\s\\S]*?)(?=\\n\\s*(?:${stop})\\s*[:\\-]|$)`, "i"));
        return match ? match[1].trim().replace(/^[-*]\s*/, "") : "";
      };
      const firstLine = clean.split("\n").map(line => line.replace(/^\s*[-*#]+\s*/, "").trim()).find(Boolean) || baseDish.name;
      const numberField = (defaultValue, ...labels) => {
        const value = field(...labels);
        const match = value.match(/\d+/);
        return match ? Number(match[0]) : defaultValue;
      };
      const kcal = numberField(baseDish.kcal, "KCAL", "CALORIAS", "CALORÍAS");
      const name = field("NOMBRE", "PLATILLO") || firstLine.replace(/^(nombre|platillo)\s*[:\-]\s*/i, "").slice(0, 90);
      const detail = field("DETALLE", "DESCRIPCION", "DESCRIPCIÓN") || `Alternativa para ${baseDish.time.toLowerCase()}.`;
      const recipe = field("RECETA") || clean || baseDish.recipe;
      return {
        ...baseDish,
        name,
        detail,
        kcal,
        protein: numberField(Math.round(kcal * 0.22 / 4), "PROTEINA", "PROTEÍNA"),
        carbs: numberField(Math.round(kcal * 0.48 / 4), "CARBS", "CARBOHIDRATOS"),
        fat: numberField(Math.round(kcal * 0.30 / 9), "GRASA", "GRASAS"),
        tag: baseDish.tag || "alternativa",
        recipe
      };
    }

    function buildDailyDishes(usuario, profile) {
      const objective = usuario?.objetivo || profile?.goal || "salud";
      const vegetarian = usuario?.dieta === "vegetariana" || profile?.preference === "vegetariano";
      const quick = profile?.preference === "sin cocinar mucho" || profile?.preference === "comida rápida y saludable";

      const plans = {
        slots: [
          ["Desayuno", "Generando desayuno", "Esperando recomendación personalizada.", 0, objective],
          ["Comida", "Generando comida", "Esperando recomendación personalizada.", 0, objective],
          ["Cena", "Generando cena", "Esperando recomendación personalizada.", 0, objective],
          ["Lunch dulce", "Generando lunch dulce", "Esperando recomendación personalizada.", 0, "dulce"]
        ]
      };

      return plans.slots.map(([time, name, detail, kcal, tag], index) => ({
        key: ["desayuno", "comida", "cena", "lunch"][index],
        time,
        name,
        detail,
        kcal,
        protein: 0,
        carbs: 0,
        fat: 0,
        tag,
        recipe: ""
      }));
    }

    function capitalize(value) {
      const text = String(value || "");
      return text ? text.charAt(0).toUpperCase() + text.slice(1) : text;
    }

    function renderGeneric(name) {
      const titleMap = {
        perfil: ["Perfil", "Datos vinculados a tu cuenta."],
        racha: ["Racha", "Seguimiento de días completos, mejores días y logros."],
        plan: ["Plan nutricional", "Consulta un plan diario según hora, día y perfil."],
        recetas: ["Recetas", "Pide una receta para hoy usando tus datos."],
        compras: ["Lista de compra", "Ingredientes generados a partir de tu plan o receta."],
        entreno: ["Entrenamientos", "Rutina y calentamiento por día de la semana."],
        progreso: ["Progreso", "Métricas guardadas desde tus ejercicios completados."],
        inferencia: ["Inferencia lógica", "Reglas internas y bitácora de decisión."]
      };
      const [title, subtitle] = titleMap[name] || ["Apartado", ""];
      $("genericTitle").textContent = title;
      $("genericSubtitle").textContent = subtitle;

      if (!resultado && !["perfil", "racha", "recetas", "compras"].includes(name)) {
        $("genericContent").innerHTML = '<div class="zero-state">Primero configura o registra un perfil para generar este apartado.</div>';
      } else if (name === "perfil") {
        $("genericContent").innerHTML = renderProfileEditor();
        bindProfileEditor();
      } else if (name === "racha") {
        $("genericContent").innerHTML = renderStreakSection();
        bindStreakSection();
        refreshStreakSection();
      } else if (name === "plan") {
        $("genericContent").innerHTML = assistantCard("plan", "Plan nutricional");
      } else if (name === "recetas") {
        $("genericContent").innerHTML = renderRecipesSection();
        bindRecipesSection();
        refreshRecipesSection();
      } else if (name === "compras") {
        $("genericContent").innerHTML = renderShoppingSection();
        bindShoppingSection();
        refreshShoppingSection();
      } else if (name === "entreno") {
        $("genericContent").innerHTML = renderTrainingSection();
        bindTrainingButtons();
      } else if (name === "progreso") {
        $("genericContent").innerHTML = renderActivityTracker();
        bindActivityTracker();
      } else if (name === "inferencia") {
        $("genericContent").innerHTML = `<article class="card"><h3>Bitácora del motor</h3><div class="code">${escapeHtml(resultado.bitacora.join("\n"))}</div></article><article class="card"><h3>Reglas de Horn</h3><div class="code">${escapeHtml(reglas.map(r => `${r.id}: ${r.clausulaHorn}`).join("\n\n"))}</div></article>`;
      }
    }

    function assistantCard(key, title) {
      const data = smartSections[key];
      const buttonText = key === "recetas" ? "Generar receta" : "Consultar";
      if (!data) {
        return `<article class="zero-state"><div><strong>${title}</strong><p>Agrega tus datos para generar esta sección.</p><button class="secondary ai-query" data-ai-section="${key}">${buttonText}</button></div></article>`;
      }
      return `<article class="card"><h3>${title}</h3><p>${escapeHtml(data.texto).replaceAll("\n", "<br>")}</p><div class="chips"><span class="chip">${escapeHtml(data.estado || "Generado")}</span><span class="chip">${escapeHtml(data.dayLabel || "hoy")}</span><span class="chip">${escapeHtml(data.timeLabel || "ahora")}</span></div><button class="secondary ai-query" data-ai-section="${key}" ${data.loading ? "disabled" : ""}>${data.loading ? "Consultando..." : key === "recetas" ? "Generar otra receta" : "Actualizar"}</button></article>`;
    }

    function renderRecipesSection() {
      const meals = recipesFromGeneratedMeals();
      if (!meals.length) {
        return `<div class="zero-state"><div><strong>Todavía no hay platillos del día</strong><p>Cuando el Dashboard termine de generar desayuno, comida, cena y lunch, aparecerán aquí.</p><button class="secondary" data-section-jump="dashboard">Ir al Dashboard</button></div></div>`;
      }

      return `<div class="recipe-grid">${meals.map(renderRecipeMealCard).join("")}</div>`;
    }

    function bindRecipesSection() {
      document.querySelectorAll("[data-section-jump]").forEach(btn => btn.addEventListener("click", () => showSection(btn.dataset.sectionJump)));
      const meals = recipesFromGeneratedMeals();

      document.querySelectorAll(".recipe-dish-view").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = meals.find(item => recipeOpenKey(item) === button.dataset.recipeKey);
          if (!dish) return;
          button.disabled = true;
          button.textContent = dish.recipe ? "Abriendo..." : "Generando...";
          await showDishRecipe(dish);
        });
      });

      document.querySelectorAll(".recipe-dish-consumed").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = meals.find(item => recipeOpenKey(item) === button.dataset.recipeKey);
          if (!dish) return;
          button.disabled = true;
          button.textContent = "Guardando...";
          await logMealConsumed(dish);
          if (section === "recetas") {
            $("genericContent").innerHTML = renderRecipesSection();
            bindRecipesSection();
            bindAssistantButtons();
          }
        });
      });

      document.querySelectorAll(".recipe-dish-change").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = meals.find(item => recipeOpenKey(item) === button.dataset.recipeKey);
          if (!dish) return;
          button.disabled = true;
          button.textContent = "Cambiando...";
          await changeDishWithAi(dish);
          await loadGeneratedMealHistory();
          if (section === "recetas") {
            $("genericContent").innerHTML = renderRecipesSection();
            bindRecipesSection();
            bindAssistantButtons();
          }
        });
      });
    }

    function renderDashboardExerciseCards() {
      const plan = currentWorkoutPlan();
      const introCard = `
        <article class="dish-card exercise-card">
          <div>
            <span>${escapeHtml(plan.dayLabel)}</span>
            <h3>${escapeHtml(plan.title)}</h3>
            <p>${escapeHtml(plan.intro)}</p>
          </div>
          <div class="chips">
            <span class="chip">${escapeHtml(plan.sportLabel)}</span>
            <span class="chip">${plan.minutes} min</span>
            <span class="chip">${plan.mode}</span>
          </div>
        </article>`;
      const itemCards = plan.items.map((item, index) => `
        <article class="dish-card exercise-card">
          <div>
            <span>${escapeHtml(item.type || "Ejercicio")}</span>
            <h3>${escapeHtml(item.title)}</h3>
            <p>${escapeHtml(item.detail)}</p>
          </div>
          <div>
            <div class="chips">
              <span class="chip">${escapeHtml(item.metric || `${plan.minutes} min`)}</span>
              <span class="chip">${escapeHtml(plan.mode)}</span>
            </div>
            ${renderExerciseActions(item, index, "dashboard")}
          </div>
        </article>`).join("");
      return introCard + itemCards;
    }

    function savedWorkoutMatchesPlan(savedWorkout, plan) {
      if (!savedWorkout) return false;
      const savedTitle = normalizeDayName(savedWorkout.title || "");
      const planTitle = normalizeDayName(plan.title || "");
      if (!savedTitle || !planTitle) return false;
      return savedTitle === planTitle || savedTitle.includes(planTitle) || planTitle.includes(savedTitle);
    }

    function bindExerciseButtons() {
      document.querySelectorAll(".exercise-action").forEach(button => {
        button.addEventListener("click", async () => {
          if (button.disabled) return;
          const plan = currentWorkoutPlan();
          const index = Number(button.dataset.exerciseIndex);
          const item = plan.items[index];
          if (!item) return;

          const done = button.dataset.exerciseValue === "done";
          const original = button.textContent;
          const card = button.closest(".exercise-card, .card");
          card?.querySelectorAll(".exercise-action").forEach(item => item.disabled = true);
          button.textContent = done ? "Calculando..." : "Guardando...";

          try {
            const metrics = done
              ? await estimateExerciseMetricsWithAi(item, index, plan)
              : { calories: 0, kilometers: 0, muscleScore: 0, durationMinutes: estimatedBlockMinutes(item, index), summary: "Bloque omitido." };
            await saveExerciseLog(item, index, plan, done, metrics, button.dataset.exerciseSource || "dashboard");
            await loadExerciseLogs();
            renderDashboardData();
            if (section === "entreno") {
              $("genericContent").innerHTML = renderTrainingSection();
              bindTrainingButtons();
            }
            if (section === "progreso") {
              $("genericContent").innerHTML = renderActivityTracker();
              bindActivityTracker();
            }
          } catch (error) {
            button.disabled = false;
            button.textContent = original;
            const note = card?.querySelector(".exercise-result");
            if (note) note.innerHTML = `<strong>No se guardó</strong><br>${escapeHtml(error.message || "Intenta de nuevo.")}`;
          }
        });
      });
    }

    function exerciseKeyFor(item, index) {
      const slug = dishSignature(item?.title || item?.type || "ejercicio").replace(/\s+/g, "-").slice(0, 70) || "ejercicio";
      return `${index + 1}-${slug}`;
    }

    function exerciseLogFor(key, date = localDateId()) {
      return exerciseLogs.find(item => item.date === date && item.exerciseKey === key);
    }

    function renderExerciseActions(item, index, source) {
      const key = exerciseKeyFor(item, index);
      const log = exerciseLogFor(key);
      const done = log?.done === true;
      const skipped = log && !log.done;
      const result = done
        ? `<div class="exercise-result"><strong>Registrado</strong><br>${Number(log.calories || 0)} kcal · ${Number(log.kilometers || 0).toFixed(1)} km · ${Number(log.durationMinutes || 0)} min · músculo ${Number(log.muscleScore || 0).toFixed(1)}</div>`
        : skipped
          ? `<div class="exercise-result"><strong>Omitido hoy</strong><br>Este bloque no suma métricas.</div>`
          : `<div class="exercise-result"><strong>Pendiente</strong><br>Al marcarlo, la app calculará tus métricas y las guardará.</div>`;
      return `
        <div class="exercise-actions">
          <button class="secondary exercise-action ${done ? "active" : ""}" data-exercise-key="${key}" data-exercise-source="${source}" data-exercise-index="${index}" data-exercise-value="done">${done ? "Hecho" : "Lo hice"}</button>
          <button class="secondary exercise-action ${skipped ? "active" : ""}" data-exercise-key="${key}" data-exercise-source="${source}" data-exercise-index="${index}" data-exercise-value="skip">${skipped ? "Omitido" : "No lo hice"}</button>
        </div>
        ${result}`;
    }

    function readMetricNumber(value) {
      if (typeof value === "number" && Number.isFinite(value)) return value;
      if (value === 0 || value === "0") return 0;
      const match = String(value ?? "").match(/-?\d+(?:[.,]\d+)?/);
      return match ? Number(match[0].replace(",", ".")) : null;
    }

    function parseExerciseMetrics(text) {
      const clean = String(text || "").replaceAll("\r", "").trim();
      const jsonText = clean.match(/\{[\s\S]*\}/)?.[0] || "";
      if (!jsonText) throw new Error("La IA no devolvió métricas en JSON.");
      let item;
      try {
        item = JSON.parse(jsonText);
      } catch {
        throw new Error("La IA devolvió métricas con formato inválido.");
      }
      const calories = readMetricNumber(item.calories ?? item.calorias ?? item.kcal);
      const kilometers = readMetricNumber(item.kilometers ?? item.kilometros ?? item.km);
      const muscleScore = readMetricNumber(item.muscleScore ?? item.muscle_score ?? item.musculo ?? item.muscle ?? item.estimuloMuscular);
      const durationMinutes = readMetricNumber(item.durationMinutes ?? item.duration_minutes ?? item.minutes ?? item.minutos ?? item.duracion);
      if ([calories, kilometers, muscleScore, durationMinutes].some(value => value === null || !Number.isFinite(value))) {
        throw new Error("La IA devolvió métricas incompletas.");
      }
      return {
        calories: Math.max(0, Math.round(calories)),
        kilometers: Math.max(0, Number(kilometers.toFixed(2))),
        muscleScore: Math.max(0, Number(muscleScore.toFixed(2))),
        durationMinutes: Math.max(0, Math.round(durationMinutes)),
        summary: String(item.summary || item.resumen || "Ejercicio registrado.").slice(0, 220)
      };
    }

    async function estimateExerciseMetricsWithAi(item, index, plan) {
      if (!resultado) {
        applyProfileToForm();
        await evaluar(false);
      }
      const profile = normalizeProfile(getProfile());
      const activity = activitySummary();
      const status = todayTrainingStatus(profile);
      const recommendations = [
        "Calcula metricas para un bloque que el usuario marco como hecho.",
        `Deporte=${profile.sport}; objetivo=${profile.goal}; nivel=${profile.level}; peso=${profile.weight} kg; edad=${profile.age}; lesion=${profile.injury ? "si" : "no"}.`,
        `Bloque=${item.title}; tipo=${item.type || "ejercicio"}; detalle=${item.detail}; metrica=${item.metric || ""}; duracion_estimada=${estimatedBlockMinutes(item, index)} min.`,
        `Modo=${plan.mode}; hoy_entrena=${status.isSelected ? "si" : "no"}; km_hoy_previos=${activity.todayKm.toFixed(1)}; km_semana=${activity.weekKm.toFixed(1)}.`,
        "Si es gimnasio o fuerza, kilometers debe ser 0. Si es running/ciclismo/cardio con distancia probable, estima kilometers prudente.",
        "Responde solo JSON con calories,kilometers,muscleScore,durationMinutes,summary."
      ];
      const data = await requestExerciseMetricsPlan({ usuario: resultado.usuario, recomendaciones: recommendations, compacto: true }, EXERCISE_TIMEOUT_MS);
      return parseExerciseMetrics(data.texto);
    }

    async function saveExerciseLog(item, index, plan, done, metrics, source) {
      if (!session) {
        openSetup("login");
        throw new Error("Inicia sesión para guardar el ejercicio.");
      }
      const profile = normalizeProfile(getProfile());
      const response = await fetch("/api/exercise/log", {
        method: "POST",
        headers: authHeaders({ "Content-Type": "application/json" }),
        body: JSON.stringify({
          date: localDateId(),
          exerciseKey: exerciseKeyFor(item, index),
          source,
          sport: normalizeSport(profile.sport),
          title: item.title,
          detail: item.detail,
          metric: item.metric || "",
          done,
          calories: done ? metrics.calories : 0,
          kilometers: done ? metrics.kilometers : 0,
          muscleScore: done ? metrics.muscleScore : 0,
          durationMinutes: metrics.durationMinutes,
          summary: metrics.summary || ""
        })
      });
      const data = await response.json().catch(() => null);
      if (!response.ok) throw new Error(data?.mensaje || data?.detail || "No se pudo guardar el ejercicio.");
      exerciseLogs = data || [];
      return true;
    }

    function recipeWorkoutPlan() {
      const profile = normalizeProfile(getProfile());
      const status = todayTrainingStatus(profile);
      const activity = activitySummary();
      const sport = normalizeSport(profile.sport || "gimnasio");
      const minutes = Math.max(20, Math.min(90, Number(profile.minutes || 45)));
      const sportLabel = sport;
      const focus = weeklyWorkoutFocus(sport, status, profile);
      const dayLabel = status.isSelected ? `Hoy toca ${status.label}` : `Día libre: ${status.label}`;
      const intro = status.isSelected
        ? `Hoy toca ${focus.title.toLowerCase()}. ${focus.detail}`
        : `Hoy es tu día libre, pero si quieres hacer algo podrías hacer esto sin cargar demasiado el cuerpo. ${focus.detail}`;
      return {
        title: status.isSelected ? focus.title : "Movimiento opcional",
        intro,
        sportLabel,
        dayLabel,
        minutes,
        mode: status.isSelected ? "entreno" : "día libre",
        focus,
        items: status.isSelected ? trainingItemsForSport(sport, minutes, activity, focus) : recoveryItemsForSport(sport, minutes, activity, focus)
      };
    }

    function trainingItemsForSport(sport, minutes, activity, focus = weeklyWorkoutFocus(sport, todayTrainingStatus(), getProfile())) {
      if (sport.includes("run") || sport.includes("carrera")) {
        return runningTrainingItems(focus, activity);
      }
      if (sport.includes("cicl")) {
        return cyclingTrainingItems(focus, activity);
      }
      return gymTrainingItems(focus);
    }

    function trainingWeekVariant(date = new Date()) {
      const start = new Date(date.getFullYear(), 0, 1);
      const dayMs = 24 * 60 * 60 * 1000;
      return Math.floor((date - start) / (7 * dayMs)) % 4;
    }

    function weeklyWorkoutFocus(sport, status = todayTrainingStatus(), profile = getProfile()) {
      const variant = trainingWeekVariant();
      const index = Math.max(0, Number(status.trainingIndex || 0));
      const count = Math.max(1, Number(status.trainingCount || selectedTrainingDays(profile).length || 1));
      if (!status.isSelected) {
        const recovery = [
          { title: "Recuperación activa", detail: "Movilidad, caminata suave y descarga sin fatigar." },
          { title: "Movilidad y core suave", detail: "Trabajo ligero de cadera, columna, hombros y abdomen." },
          { title: "Cardio regenerativo", detail: "Movimiento muy cómodo para soltar sin cargar piernas." },
          { title: "Descarga técnica", detail: "Técnica fácil y respiración para llegar fresco al siguiente entreno." }
        ];
        return { ...recovery[variant % recovery.length], index, count, variant };
      }

      const normalizedSport = normalizeSport(sport);
      const pick = (list) => ({ ...list[(count === 1 ? index + variant : index) % list.length], index, count, variant });
      if (normalizedSport === "running") {
        if (count === 1) return pick([
          { title: "Rodaje base", detail: "Base aeróbica cómoda con técnica limpia." },
          { title: "Tempo suave", detail: "Ritmo controlado, sin llegar al máximo." },
          { title: "Cuestas cortas", detail: "Potencia y técnica con subidas breves." },
          { title: "Fartlek ligero", detail: "Cambios de ritmo por sensaciones." }
        ]);
        if (count === 2) return pick([
          { title: "Técnica y ritmo", detail: "Cadencia, postura y bloques cortos." },
          { title: "Fondo suave", detail: "Distancia cómoda para construir resistencia." }
        ]);
        return pick([
          { title: "Rodaje suave", detail: "Base aeróbica y técnica sin fatiga." },
          { title: "Intervalos controlados", detail: "Cambios de ritmo con recuperación real." },
          { title: "Fondo semanal", detail: "Distancia cómoda, sin sprintar." },
          { title: "Recuperación activa", detail: "Trote muy suave o movilidad." }
        ]);
      }
      if (normalizedSport === "ciclismo") {
        if (count === 1) return pick([
          { title: "Rodaje base", detail: "Cadencia cómoda y técnica estable." },
          { title: "Cadencia alta", detail: "Pedaleo ágil sin mucha carga." },
          { title: "Tempo controlado", detail: "Bloques moderados sostenidos." },
          { title: "Fuerza en subida", detail: "Baja cadencia controlada." }
        ]);
        if (count === 2) return pick([
          { title: "Cadencia y técnica", detail: "Pedaleo ágil con control." },
          { title: "Fondo suave", detail: "Rodaje largo cómodo." }
        ]);
        return pick([
          { title: "Resistencia base", detail: "Zona cómoda y constante." },
          { title: "Cadencia e intervalos", detail: "Bloques cortos de cadencia alta." },
          { title: "Fuerza en subida", detail: "Pierna fuerte con baja cadencia controlada." },
          { title: "Rodaje regenerativo", detail: "Descarga muy suave." }
        ]);
      }

      if (count === 1) return pick([
        { title: "Full body técnico", detail: "Todo el cuerpo con volumen moderado." },
        { title: "Full body fuerza", detail: "Básicos con descanso amplio." },
        { title: "Full body hipertrofia", detail: "Más repeticiones y bombeo controlado." },
        { title: "Circuito fuerza-cardio", detail: "Fuerza ligera con acondicionamiento." }
      ]);
      if (count === 2) return pick([
        { title: "Torso", detail: "Pecho, espalda, hombro y brazos." },
        { title: "Pierna y core", detail: "Pierna, glúteo y abdomen." }
      ]);
      if (count === 3) return pick([
        { title: "Empuje de torso", detail: "Pecho, hombro y tríceps." },
        { title: "Pierna y core", detail: "Pierna, glúteo y abdomen." },
        { title: "Tirón y cardio", detail: "Espalda, bíceps y cardio corto." }
      ]);
      if (count === 4) return pick([
        { title: "Empuje", detail: "Pecho, hombro y tríceps." },
        { title: "Tirón", detail: "Espalda y bíceps." },
        { title: "Pierna", detail: "Pierna y glúteo." },
        { title: "Cardio y core", detail: "Condición y abdomen." }
      ]);
      return pick([
        { title: "Empuje", detail: "Pecho, hombro y tríceps." },
        { title: "Tirón", detail: "Espalda y bíceps." },
        { title: "Pierna", detail: "Pierna y glúteo." },
        { title: "Cardio y core", detail: "Condición y abdomen." },
        { title: "Full body ligero", detail: "Técnica y bombeo sin agotar." }
      ]);
    }

    function gymTrainingItems(focus) {
      const title = normalizeDayName(focus.title);
      const variant = Number(focus.variant || 0) % 4;
      const warmup = { type: "Calentar", title: "Calentamiento", detail: "Cardio suave + movilidad de articulaciones que vas a usar.", metric: "8 min" };
      const close = { type: "Cierre", title: "Descarga", detail: "Movilidad suave, respiración y estiramiento sin dolor.", metric: "5 min" };
      if (title.includes("empuje")) {
        const main = [
          { title: "Press principal", detail: "Press de pecho en máquina o mancuernas, sin llegar al fallo.", metric: "4 x 8-10" },
          { title: "Press inclinado", detail: "Press inclinado con mancuernas o máquina, recorrido limpio.", metric: "4 x 10" },
          { title: "Press pecho + aperturas", detail: "Press moderado y aperturas controladas para pecho.", metric: "3 x 10-12" },
          { title: "Fondos asistidos", detail: "Fondos asistidos o press cerrado para empuje fuerte.", metric: "3 x 8-10" }
        ][variant];
        const shoulder = [
          { title: "Press hombro", detail: "Press de hombro y elevaciones laterales controladas.", metric: "3 x 10-12" },
          { title: "Laterales + face pull", detail: "Hombro lateral y estabilidad escapular.", metric: "3 x 12-15" },
          { title: "Press Arnold ligero", detail: "Movimiento controlado sin forzar hombros.", metric: "3 x 10" },
          { title: "Elevaciones laterales", detail: "Bombeo limpio, sin balancear el cuerpo.", metric: "4 x 12" }
        ][variant];
        return [
          warmup,
          { type: "Pecho", ...main },
          { type: "Hombro", ...shoulder },
          { type: "Tríceps", title: "Extensión tríceps", detail: "Polea o fondos asistidos, cuidando codos.", metric: "3 x 12" },
          close
        ];
      }
      if (title.includes("tiron")) {
        const back = [
          { title: "Jalón al pecho", detail: "Jalón controlado, pecho arriba y sin balanceo.", metric: "4 x 8-12" },
          { title: "Remo con apoyo", detail: "Remo en máquina o banco, espalda estable.", metric: "4 x 10" },
          { title: "Jalón neutro", detail: "Agarre neutro, controlando la subida.", metric: "3 x 10-12" },
          { title: "Remo unilateral", detail: "Un lado a la vez para corregir asimetrías.", metric: "3 x 10 c/lado" }
        ][variant];
        const second = [
          { title: "Remo sentado", detail: "Remo con pausa corta apretando espalda.", metric: "3 x 10-12" },
          { title: "Pullover en polea", detail: "Dorsal sin cargar bíceps de más.", metric: "3 x 12" },
          { title: "Face pull", detail: "Deltoide posterior y postura.", metric: "3 x 15" },
          { title: "Pájaros", detail: "Posterior de hombro lento y limpio.", metric: "3 x 12" }
        ][variant];
        return [
          warmup,
          { type: "Espalda", ...back },
          { type: "Remo", ...second },
          { type: "Bíceps", title: "Curl bíceps", detail: "Curl en polea o mancuernas con técnica limpia.", metric: "3 x 12" },
          { type: "Cardio", title: "Cardio corto", detail: "Caminata inclinada, bici o elíptica moderada.", metric: "8-12 min" },
          close
        ];
      }
      if (title.includes("pierna")) {
        const leg = [
          { title: "Prensa o sentadilla", detail: "Trabajo principal de pierna, controlando profundidad.", metric: "4 x 8-10" },
          { title: "Sentadilla goblet", detail: "Sentadilla con mancuerna, técnica limpia.", metric: "4 x 10" },
          { title: "Hip thrust", detail: "Glúteo fuerte con pausa arriba.", metric: "4 x 8-12" },
          { title: "Zancadas", detail: "Paso estable, rodilla alineada y control.", metric: "3 x 10 c/lado" }
        ][variant];
        const accessory = [
          { title: "Curl femoral y extensiones", detail: "Aísla femoral y cuádriceps sin rebotes.", metric: "3 x 12" },
          { title: "Peso muerto rumano", detail: "Bisagra de cadera, espalda neutra y lento.", metric: "3 x 10" },
          { title: "Abductores y gemelos", detail: "Glúteo medio y pantorrilla con control.", metric: "3 x 12-15" },
          { title: "Step-ups", detail: "Subida a banco bajo con control.", metric: "3 x 10 c/lado" }
        ][variant];
        return [
          warmup,
          { type: "Pierna", ...leg },
          { type: "Accesorio", ...accessory },
          { type: "Core", title: "Plancha", detail: "Abdomen firme sin arquear la espalda.", metric: "3 x 30 s" },
          close
        ];
      }
      if (title.includes("cardio") || title.includes("circuito")) {
        return [
          warmup,
          { type: "Circuito", title: "Circuito fuerza", detail: "Remo, empuje, sentadilla ligera y core en rondas.", metric: "4 rondas" },
          { type: "Cardio", title: "Intervalos suaves", detail: "Bici o caminata: alterna cómodo y moderado.", metric: "10-14 min" },
          { type: "Core", title: "Core dinámico", detail: "Dead bug, bird dog y plancha lateral.", metric: "3 rondas" },
          close
        ];
      }
      return [
        warmup,
        { type: "Fuerza", title: "Patrón dominante", detail: "Un básico de pierna o torso con técnica limpia.", metric: "3 x 8-10" },
        { type: "Torso", title: "Empuje y tirón", detail: "Un press y un remo para balancear el cuerpo.", metric: "3 x 10" },
        { type: "Accesorios", title: "Accesorios ligeros", detail: "Hombro, glúteo o abdomen según energía.", metric: "2-3 rondas" },
        close
      ];
    }

    function runningTrainingItems(focus, activity) {
      const title = normalizeDayName(focus.title);
      const warmup = { type: "Calentar", title: "Calentamiento", detail: "Caminata/trote suave + movilidad de tobillo, cadera y rodilla.", metric: "8 min" };
      const close = { type: "Cierre", title: "Descarga", detail: "Caminata suave y estiramiento de gemelo, isquio y cadera.", metric: "5 min" };
      if (title.includes("interval")) {
        return [warmup, { type: "Calidad", title: "Intervalos", detail: "Bloques rápidos controlados con recuperación caminando o trotando.", metric: "6 x 1 min" }, { type: "Técnica", title: "Cadencia", detail: "Skipping, talones al glúteo y zancada corta.", metric: "3 rondas" }, close];
      }
      if (title.includes("fondo")) {
        return [warmup, { type: "Fondo", title: "Fondo cómodo", detail: "Ritmo conversacional, sin buscar marca.", metric: activity.todayKm > 0 ? "15-20 min" : "25-40 min" }, { type: "Core", title: "Core runner", detail: "Plancha, bird dog y puente de glúteo.", metric: "2 rondas" }, close];
      }
      if (title.includes("cuesta")) {
        return [warmup, { type: "Potencia", title: "Cuestas cortas", detail: "Subidas breves, bajada caminando para recuperar.", metric: "6 x 20 s" }, { type: "Técnica", title: "Postura", detail: "Braceo, mirada al frente y pasos cortos.", metric: "3 rondas" }, close];
      }
      return [warmup, { type: "Base", title: "Rodaje suave", detail: "Ritmo cómodo para construir resistencia.", metric: activity.todayKm > 0 ? "15 min" : "20-30 min" }, { type: "Técnica", title: "Técnica de carrera", detail: "Cadencia, postura y respiración controlada.", metric: "3 rondas" }, close];
    }

    function cyclingTrainingItems(focus, activity) {
      const title = normalizeDayName(focus.title);
      const warmup = { type: "Calentar", title: "Calentamiento", detail: "Pedaleo fácil subiendo cadencia poco a poco.", metric: "10 min" };
      const close = { type: "Cierre", title: "Descarga", detail: "Pedaleo muy suave y movilidad de cadera/espalda.", metric: "5 min" };
      if (title.includes("interval")) {
        return [warmup, { type: "Intervalos", title: "Bloques de cadencia", detail: "Cadencia alta con recuperación fácil.", metric: "6 x 2 min" }, { type: "Core", title: "Core ciclista", detail: "Plancha, puente de glúteo y bird dog.", metric: "2 rondas" }, close];
      }
      if (title.includes("subida") || title.includes("fuerza")) {
        return [warmup, { type: "Fuerza", title: "Baja cadencia", detail: "Pedaleo pesado controlado, sin dolor de rodilla.", metric: "5 x 3 min" }, { type: "Movilidad", title: "Cadera y espalda", detail: "Movilidad para soltar posición de bici.", metric: "8 min" }, close];
      }
      if (title.includes("fondo")) {
        return [warmup, { type: "Fondo", title: "Rodaje largo suave", detail: "Ritmo constante y cómodo.", metric: activity.todayKm > 0 ? "20-30 min" : "35-60 min" }, { type: "Técnica", title: "Cadencia estable", detail: "Pedaleo redondo sin brincar en el asiento.", metric: "8 min" }, close];
      }
      return [warmup, { type: "Base", title: "Resistencia base", detail: "Zona cómoda y respiración controlada.", metric: "25-40 min" }, { type: "Técnica", title: "Cadencia", detail: "Bloques ágiles sin subir demasiado la intensidad.", metric: "4 x 2 min" }, close];
    }

    function recoveryItemsForSport(sport, minutes, activity) {
      const walk = activity.todayKm > 0 ? "Ya registraste movimiento; mantén todo muy suave." : "Caminata suave de 15 a 25 min.";
      if (sport.includes("run") || sport.includes("carrera")) {
        return [
          { type: "Día libre", title: "Trote o caminata", detail: `${walk} Nada de series ni ritmo fuerte.`, metric: "15-25 min" },
          { type: "Movilidad", title: "Piernas sueltas", detail: "Tobillo, pantorrilla, cadera e isquios.", metric: "10 min" },
          { type: "Core", title: "Core suave", detail: "Dead bug, bird dog y plancha corta.", metric: "2 rondas" },
          { type: "Cierre", title: "Descarga", detail: "Respiración lenta y estiramiento sin dolor.", metric: "5 min" }
        ];
      }
      if (sport.includes("cicl")) {
        return [
          { type: "Día libre", title: "Rodaje opcional", detail: "Muy fácil, sin subir intensidad.", metric: "15-25 min" },
          { type: "Movilidad", title: "Cadera y espalda", detail: "Cadera, espalda baja y cuello.", metric: "10 min" },
          { type: "Activación", title: "Glúteo y core", detail: "Puente de glúteo y bird dog.", metric: "2 rondas" },
          { type: "Descanso", title: "Recupera piernas", detail: "Prioriza hidratación y sueño.", metric: "hoy" }
        ];
      }
      return [
        { type: "Día libre", title: "Cardio suave", detail: activity.todayKm > 0 ? "Ya te moviste; solo camina suave si te apetece." : "Caminata o bici suave, sin exigirte.", metric: "12-20 min" },
        { type: "Pierna", title: "Sentadillas", detail: "Sentadillas controladas, sin peso y sin llegar al fallo.", metric: "30 reps" },
        { type: "Empuje", title: "Lagartijas", detail: "Lagartijas normales o apoyando rodillas si hace falta.", metric: "20 reps" },
        { type: "Movilidad", title: "Soltar cuerpo", detail: "Hombros, columna, cadera y tobillos; termina fresco.", metric: "10 min" }
      ];
    }

    async function refreshRecipesSection() {
      if (!session) return;
      if (!resultado && getProfile()?.configured) {
        applyProfileToForm();
        await evaluar(false);
      }
      await syncDashboardDishesToDatabase(dashboardDishesForDate());
      await Promise.all([loadRecipeMealHistory(), loadTodayMealLogs()]);
      if (section === "recetas") {
        $("genericContent").innerHTML = renderRecipesSection();
        bindRecipesSection();
        bindAssistantButtons();
      }
    }

    async function refreshShoppingSection() {
      if (!session) return;
      if (!resultado && getProfile()?.configured) {
        applyProfileToForm();
        await evaluar(false);
      }
      await syncDashboardDishesToDatabase(dashboardDishesForDate());
      await Promise.all([loadRecipeMealHistory(), loadTodayMealLogs()]);
      if (section === "compras") {
        $("genericContent").innerHTML = renderShoppingSection();
        bindShoppingSection();
        bindAssistantButtons();
      }
    }

    function recipesFromGeneratedMeals() {
      const seen = new Set();
      const savedDishes = recipeMealHistory.map(generatedEntryToDish);
      return savedDishes
        .filter(dish => dish?.name && dishNutritionReady(dish))
        .filter(dish => {
          const key = recipeOpenKey(dish);
          if (seen.has(key)) return false;
          seen.add(key);
          return true;
        });
    }

    function recipeOpenKey(dish) {
      return `${dish?.date || localDateId()}:${dish?.key || ""}`;
    }

    function renderRecipeMealCard(dish) {
      const key = recipeOpenKey(dish);
      const isToday = dish.date === localDateId();
      const canUseTodayActions = isToday && Boolean(resultado);
      const consumed = isToday && hasConsumedMeal(dish.key);
      const hasRecipe = Boolean(String(dish.recipe || "").trim());
      const isLoading = loadingRecipeKey === key;
      const isOpen = openedRecipeKey === key && hasRecipe;
      const errorText = recipeErrors[key] || "";
      return `
        <article class="dish-card recipe-card ${isOpen && !consumed ? "expanded" : ""}">
          <header>
            <div>
              <span class="pill">${escapeHtml(dish.time)}</span>
              <h3>${escapeHtml(dish.name)}</h3>
            </div>
            <span class="ico ${hasRecipe ? "ico-check" : "ico-recipes"}"></span>
          </header>
          <p>${escapeHtml(dish.detail)}</p>
          <div class="chips">
            <span class="chip">${escapeHtml(dish.date || "hoy")}</span>
            <span class="chip">${dish.kcal} kcal</span>
            <span class="chip">${dish.protein}P/${dish.carbs}C/${dish.fat}G</span>
          </div>
          ${isLoading ? `<div class="recipe-full">Generando receta...</div>` : errorText ? `<div class="recipe-full">${escapeHtml(errorText)}</div>` : isOpen && !consumed ? `<div class="recipe-full">${renderRecipeText(dish.recipe)}</div>` : ""}
          <div class="recipe-actions">
            ${canUseTodayActions ? `<button class="secondary recipe-dish-consumed" data-recipe-key="${key}" ${consumed ? "disabled" : ""}>${consumed ? "Guardado" : "Lo consumí"}</button>` : ""}
            ${canUseTodayActions ? `<button class="secondary recipe-dish-change" data-recipe-key="${key}" ${consumed ? "disabled" : ""}>Cambiar</button>` : ""}
            <button class="secondary recipe-dish-view" data-recipe-key="${key}" ${isLoading || consumed ? "disabled" : ""}>${consumed ? "Consumido" : isLoading ? "Generando..." : hasRecipe && isOpen ? "Ocultar receta" : "Receta"}</button>
          </div>
        </article>
      `;
    }

    async function loadStreakData() {
      if (!session) {
        streakData = null;
        return null;
      }
      const response = await fetch(`/api/streak?date=${localDateId()}`, { headers: authHeaders() });
      if (!response.ok) throw new Error("No se pudo cargar la racha.");
      streakData = await response.json();
      return streakData;
    }

    function refreshStreakSection() {
      if (!session || streakLoading) return;
      streakLoading = true;
      loadStreakData()
        .catch(() => { streakData = null; })
        .finally(() => {
          streakLoading = false;
          if (section === "racha") {
            $("genericContent").innerHTML = renderStreakSection();
            bindStreakSection();
          }
        });
    }

    function bindStreakSection() {
      document.querySelectorAll("[data-streak-dashboard]").forEach(btn => {
        btn.addEventListener("click", () => showSection("dashboard"));
      });
      document.querySelectorAll("[data-streak-all]").forEach(btn => {
        btn.addEventListener("click", () => {
          $("genericContent").innerHTML = renderAllAchievementsSection();
          bindStreakSection();
        });
      });
      document.querySelectorAll("[data-streak-back]").forEach(btn => {
        btn.addEventListener("click", () => {
          $("genericContent").innerHTML = renderStreakSection();
          bindStreakSection();
        });
      });
    }

    function streakDefaultData(message = "Todavía no hay racha activa. Completa tus platillos para encenderla.") {
      return {
        currentStreak: 0,
        bestStreak: 0,
        perfectDays: 0,
        totalConsumedMeals: 0,
        bestDays: [],
        recentDays: [],
        achievements: [],
        message
      };
    }

    function percentValue(value) {
      return Math.max(0, Math.min(100, Number(value || 0)));
    }

    function buildStreakWeek(recentDays = []) {
      const source = recentDays?.length ? recentDays : buildEmptyRecentDays();
      const byDate = new Map(source.map(day => [day.date, day]));
      const today = new Date();
      const monday = new Date(today);
      monday.setHours(0, 0, 0, 0);
      monday.setDate(today.getDate() - ((today.getDay() + 6) % 7));
      const labels = ["LUN", "MAR", "MIÉ", "JUE", "VIE", "SÁB", "DOM"];
      return labels.map((label, index) => {
        const date = new Date(monday);
        date.setDate(monday.getDate() + index);
        const id = localDateId(date);
        return {
          label,
          ...(byDate.get(id) || {
            date: id,
            dayLabel: label.toLowerCase(),
            generated: 0,
            consumed: 0,
            percent: 0,
            kcal: 0,
            protein: 0,
            perfect: false
          })
        };
      });
    }

    function nextStreakGoal(data) {
      const current = Number(data.currentStreak || 0);
      const best = Number(data.bestStreak || 0);
      const perfect = Number(data.perfectDays || 0);
      const consumed = Number(data.totalConsumedMeals || 0);
      const streakMax = Math.max(current, best);
      if (perfect < 1) {
        return { title: "Completa tu primer día", detail: "Registra todos tus platillos de hoy y da el primer paso hacia tu racha.", current: perfect, target: 1, tone: "racha-cyan" };
      }
      if (streakMax < 3) {
        return { title: "Alcanza 3 días seguidos", detail: "Mantén tus platillos completos por tres días consecutivos.", current: streakMax, target: 3, tone: "racha-purple" };
      }
      if (consumed < 10) {
        return { title: "Registra 10 platillos", detail: "Marca tus platillos consumidos para fortalecer tu historial.", current: consumed, target: 10, tone: "racha-orange" };
      }
      if (streakMax < 7) {
        return { title: "Semana perfecta", detail: "Completa siete días seguidos al 100%.", current: streakMax, target: 7, tone: "racha-blue" };
      }
      return { title: "Mantén la constancia", detail: "Sigue cerrando tus días completos y supera tu mejor racha.", current: current, target: Math.max(current + 1, 8), tone: "racha-cyan" };
    }

    function streakAchievements(data, expanded = false) {
      const current = Number(data.currentStreak || 0);
      const best = Number(data.bestStreak || 0);
      const perfect = Number(data.perfectDays || 0);
      const consumed = Number(data.totalConsumedMeals || 0);
      const streakMax = Math.max(current, best);
      const earnedKeys = new Set((data.achievements || []).map(item => item.key));
      const items = [
        { key: "primer_100", icon: "ico-calendar-check", tone: "racha-cyan", title: "Primer día<br>completo", detail: "Completa tu primer día al 100%", current: Math.min(perfect, 1), target: 1 },
        { key: "racha_3", icon: "ico-streak", tone: "racha-purple", title: "3 días seguidos", detail: "Completa 3 días consecutivos", current: Math.min(streakMax, 3), target: 3 },
        { key: "dia_100", icon: "ico-target", tone: "racha-blue", title: "Día al 100%", detail: "Completa un día al 100%", current: Math.min(perfect, 1), target: 1 },
        { key: "comidas_10", icon: "ico-utensils", tone: "racha-orange", title: "10 platillos<br>consumidos", detail: "Consume 10 platillos en total", current: Math.min(consumed, 10), target: 10 }
      ];
      if (expanded) {
        items.push(
          { key: "primer_paso", icon: "ico-shoe", tone: "racha-green", title: "Primer paso", detail: "Registra tu primer platillo.", current: Math.min(consumed, 1), target: 1 },
          { key: "racha_2", icon: "ico-streak", tone: "racha-purple", title: "Racha encendida", detail: "Completa 2 días seguidos.", current: Math.min(streakMax, 2), target: 2 },
          { key: "racha_7", icon: "ico-streak", tone: "racha-orange", title: "Semana en fuego", detail: "Completa 7 días seguidos.", current: Math.min(streakMax, 7), target: 7 },
          { key: "perfectos_3", icon: "ico-target", tone: "racha-blue", title: "3 días perfectos", detail: "Logra 3 días al 100%.", current: Math.min(perfect, 3), target: 3 },
          { key: "comidas_25", icon: "ico-utensils", tone: "racha-orange", title: "25 platillos<br>consumidos", detail: "Registra 25 platillos en total.", current: Math.min(consumed, 25), target: 25 },
          { key: "semana_cumplida", icon: "ico-calendar-check", tone: "racha-green", title: "Semana cumplida", detail: "Completa todos los días de la semana.", current: Math.min(perfect, 7), target: 7 },
          { key: "volver", icon: "ico-heart", tone: "racha-cyan", title: "Volví por mí", detail: "Retoma después de perder la racha.", current: 0, target: 1 },
          { key: "leyenda", icon: "ico-star", tone: "racha-orange", title: "Modo leyenda", detail: "Alcanza 100 días de actividad.", current: Math.min(streakMax, 100), target: 100 }
        );
      }
      return items.map(item => ({
        ...item,
        active: item.current >= item.target || earnedKeys.has(item.key),
        percent: Math.round((Number(item.current || 0) / Number(item.target || 1)) * 100)
      }));
    }

    function renderStreakAchievement(item) {
      return `
        <div class="racha-achievement ${item.active ? "active" : "locked"} ${item.tone}">
          <span class="racha-lock" aria-hidden="true"></span>
          <div class="racha-ach-icon"><span class="ico ${item.icon}"></span></div>
          <h3>${item.title}</h3>
          <p>${escapeHtml(item.detail)}</p>
          <span class="racha-progress-text">${Number(item.current || 0)}/${Number(item.target || 0)}</span>
        </div>
      `;
    }

    function renderAllAchievementsSection() {
      const data = streakData || streakDefaultData();
      const achievements = streakAchievements(data, true);
      const unlocked = achievements.filter(item => item.active).length;
      const total = achievements.length;
      const goal = nextStreakGoal(data);
      const progress = Math.min(100, Math.round((Number(goal.current || 0) / Number(goal.target || 1)) * 100));
      return `
        <main class="racha-page">
          <header class="racha-header">
            <button type="button" class="secondary" data-streak-back aria-label="Volver">←</button>
            <div class="racha-logo"><span class="ico ico-streak"></span></div>
            <div>
              <h1>Todos los logros</h1>
              <p>Desbloquea hitos de constancia, días perfectos y progreso acumulado.</p>
            </div>
          </header>
          <section class="racha-stats">
            <article class="racha-stat-card"><div class="racha-stat-icon racha-cyan"><span class="ico ico-streak"></span></div><div><div class="racha-stat-number">${unlocked}</div><div class="racha-stat-label">Desbloqueados</div></div></article>
            <article class="racha-stat-card"><div class="racha-stat-icon racha-purple"><span class="ico ico-ring"></span></div><div><div class="racha-stat-number">${total - unlocked}</div><div class="racha-stat-label">En progreso</div></div></article>
            <article class="racha-stat-card"><div class="racha-stat-icon racha-orange"><span class="ico ico-lock"></span></div><div><div class="racha-stat-number">${total - unlocked}</div><div class="racha-stat-label">Bloqueados</div></div></article>
            <article class="racha-stat-card"><div class="racha-stat-icon racha-blue"><span class="ico ico-target"></span></div><div><div class="racha-stat-number">${Math.round((unlocked / Math.max(total, 1)) * 100)}%</div><div class="racha-stat-label">${unlocked} de ${total} logros</div></div></article>
          </section>
          <section class="racha-bottom-grid" style="grid-template-columns:minmax(0,1fr) minmax(320px,.34fr)">
            <article class="racha-panel">
              <div class="racha-achievements" style="grid-template-columns:repeat(auto-fit,minmax(180px,1fr))">${achievements.map(renderStreakAchievement).join("")}</div>
            </article>
            <article class="racha-panel racha-goal-card">
              <div class="racha-panel-title" style="justify-content:center"><span class="ico ico-streak"></span><span>Tu próximo logro</span></div>
              <div class="racha-goal-illustration"><span class="ico ico-streak"></span></div>
              <h2>${escapeHtml(goal.title)}</h2>
              <p>${escapeHtml(goal.detail)}</p>
              <div class="track"><span style="--w:${progress}%;--c:var(--violet)"></span></div>
              <button type="button" class="racha-cta" data-streak-dashboard><span class="ico ico-plan"></span>Ir a mis platillos</button>
            </article>
          </section>
        </main>
      `;
    }

    function renderStreakSection() {
      if (!session) {
        streakData = streakDefaultData("Inicia sesión para conservar tus días completos.");
      }

      const data = streakData || streakDefaultData();
      const recent = data.recentDays?.length ? data.recentDays : buildEmptyRecentDays();
      const today = recent.find(day => day.date === localDateId()) || recent[0] || { percent: 0 };
      const todayPercent = percentValue(today.percent);
      const current = Number(data.currentStreak || 0);
      const heroTitle = current > 0 ? `Vas con ${current} día${current === 1 ? "" : "s"} de racha` : "¡Aún no hay racha activa!";
      const goal = nextStreakGoal(data);
      const goalProgress = Math.min(100, Math.round((Number(goal.current || 0) / Number(goal.target || 1)) * 100));
      const achievements = streakAchievements(data, false);
      const weekHtml = buildStreakWeek(recent).map(day => {
        const percent = percentValue(day.percent);
        return `
        <div class="racha-day">
          <span>${escapeHtml(day.label)}</span>
          <div class="racha-circle" style="--p:${percent}%"></div>
          <b>${percent}%</b>
        </div>
        `;
      }).join("");

      return `
        <main class="racha-page">
          <header class="racha-header">
            <div class="racha-logo"><span class="ico ico-streak"></span></div>
            <div>
              <h1>Racha</h1>
              <p>Seguimiento de días completos, mejores días y logros.</p>
            </div>
          </header>

          <section class="racha-hero">
            <div class="racha-hero-left">
              <div class="racha-hero-icon">
                <span class="ico ico-plan"></span>
                <span class="ico ico-utensils mini"></span>
              </div>
              <div class="racha-copy">
                <div class="racha-eyebrow">Días en racha</div>
                <div class="racha-number">${current}</div>
                <strong>${escapeHtml(heroTitle)}</strong>
                <p>${escapeHtml(data.message || "Completa tus platillos cada día para empezar a construir tu racha.")}</p>
              </div>
            </div>
            <div class="racha-hero-right">
              <div class="racha-ring" style="--p:${todayPercent}%">
                <div class="racha-ring-content">
                  <b>${todayPercent}%</b>
                  <span>Rumbo al 100%</span>
                </div>
              </div>
            </div>
          </section>

          <section class="racha-stats">
            <article class="racha-stat-card"><div class="racha-stat-icon racha-green"><span class="ico ico-graph"></span></div><div><div class="racha-stat-number">${current}</div><div class="racha-stat-label">Racha actual</div></div></article>
            <article class="racha-stat-card"><div class="racha-stat-icon racha-purple"><span class="ico ico-star"></span></div><div><div class="racha-stat-number">${Number(data.bestStreak || 0)}</div><div class="racha-stat-label">Mejor racha</div></div></article>
            <article class="racha-stat-card"><div class="racha-stat-icon racha-blue"><span class="ico ico-target"></span></div><div><div class="racha-stat-number">${Number(data.perfectDays || 0)}</div><div class="racha-stat-label">Días perfectos<br>(al 100%)</div></div></article>
            <article class="racha-stat-card"><div class="racha-stat-icon racha-orange"><span class="ico ico-utensils"></span></div><div><div class="racha-stat-number">${Number(data.totalConsumedMeals || 0)}</div><div class="racha-stat-label">Platillos consumidos</div></div></article>
          </section>

          <section class="racha-bottom-grid">
            <article class="racha-panel">
              <div class="racha-panel-header">
                <div class="racha-panel-title"><span class="ico ico-streak"></span><span>Logros</span></div>
                <button type="button" class="racha-see-all" data-streak-all>Ver todos <span>›</span></button>
              </div>
              <div class="racha-achievements">${achievements.map(renderStreakAchievement).join("")}</div>
            </article>

            <article class="racha-panel racha-goal-card">
              <div class="racha-panel-title"><span class="ico ico-streak"></span><span>Meta siguiente</span></div>
              <div class="racha-goal-illustration"><span class="ico ico-plan"></span></div>
              <h2>${escapeHtml(goal.title)}</h2>
              <p>${escapeHtml(goal.detail)}</p>
              <div class="track" style="margin-bottom:18px"><span style="--w:${goalProgress}%;--c:var(--violet)"></span></div>
              <button type="button" class="racha-cta" data-streak-dashboard><span class="ico ico-plan"></span>Ir a mis platillos</button>
            </article>

            <article class="racha-panel racha-weekly">
              <div class="racha-panel-title"><span class="ico ico-plan"></span><span>Progreso semanal</span></div>
              <div class="racha-week-days">${weekHtml}</div>
              <div class="racha-weekly-note">
                <span class="ico ico-progress"></span>
                <div><strong>Completa tus platillos cada día</strong><p>Tu consistencia de hoy construye tu mejor versión.</p></div>
              </div>
            </article>
          </section>

          <footer class="racha-footer"><span class="ico ico-user"></span><span>La constancia transforma pequeños pasos en grandes logros.</span></footer>
        </main>
      `;
    }

    function buildEmptyRecentDays() {
      return Array.from({ length: 7 }, (_, index) => {
        const date = new Date();
        date.setDate(date.getDate() - index);
        return {
          date: localDateId(date),
          dayLabel: currentDayLabel(date),
          generated: 0,
          consumed: 0,
          percent: 0,
          kcal: 0,
          protein: 0,
          perfect: false
        };
      });
    }

    function renderProfileEditor() {
      const profile = normalizeProfile(getProfile());
      const avatar = profile.avatar === "woman" ? "/assets/profile/default-woman.png" : "/assets/profile/default-man.png";
      const dayButtons = ["lunes", "martes", "miércoles", "jueves", "viernes", "sábado", "domingo"].map(day => {
        const active = selectedTrainingDays(profile).map(normalizeDayName).includes(normalizeDayName(day));
        return `<button type="button" data-profile-day="${day}" class="${active ? "active" : ""}">${day.slice(0, 3)}</button>`;
      }).join("");

      return `
        <article class="card" style="display:grid;grid-template-columns:140px 1fr;gap:18px;align-items:center">
          <img src="${avatar}" alt="Perfil" style="width:140px;height:140px;border-radius:999px;object-fit:cover;border:1px solid var(--line)">
          <div>
            <h3>${escapeHtml(session?.nombre || "Invitado")}</h3>
            <p>${session ? "Cuenta activa y perfil listo." : "Inicia sesión para conservar cambios."}</p>
            <div class="chips">
              <span class="chip">${escapeHtml(profile.sport)}</span>
              <span class="chip">${profile.weight} kg</span>
              <span class="chip">${profile.frequency}/7 días</span>
              <span class="chip">${escapeHtml(profile.goal)}</span>
            </div>
          </div>
        </article>

        <article class="card">
          <h3>Cuenta</h3>
          <div class="grid-2">
            <div><label for="profileName">Nombre</label><input id="profileName" value="${escapeHtml(session?.nombre || "")}" placeholder="Tu nombre"></div>
            <div><label for="profileUser">Usuario</label><input id="profileUser" value="${escapeHtml(session?.usuario || "")}" placeholder="usuario"></div>
          </div>
          <div class="grid-2">
            <div><label for="profileEmail">Correo</label><input id="profileEmail" type="email" value="${escapeHtml(session?.correo || "")}" placeholder="correo@ejemplo.com"></div>
            <div><label for="profilePhone">Número</label><input id="profilePhone" type="tel" value="${escapeHtml(session?.telefono || "")}" placeholder="Teléfono"></div>
          </div>
          <label for="profilePass">Nueva contraseña</label><input id="profilePass" type="password" placeholder="Dejar vacío para no cambiar">
        </article>

        <article class="card">
          <h3>Datos deportivos y nutricionales</h3>
          <div class="grid-2">
            <div><label for="profileAvatar">Avatar</label><select id="profileAvatar"><option value="man">Hombre por defecto</option><option value="woman">Mujer por defecto</option></select></div>
            <div><label for="profileSport">Deporte principal</label><select id="profileSport"><option>gimnasio</option><option>running</option><option>ciclismo</option></select></div>
          </div>
          <div class="grid-2">
            <div><label for="profilePlace">Lugar</label><select id="profilePlace"><option>casa</option><option>gimnasio</option><option>parque</option></select></div>
            <div><label for="profileEquipment">Equipo</label><select id="profileEquipment"><option>sin equipo</option><option>mancuernas</option><option>maquinas</option><option>barra</option></select></div>
          </div>
          <div class="grid-2">
            <div><label for="profileWeight">Peso actual</label><input id="profileWeight" type="number" min="35" max="180" value="${profile.weight}"></div>
            <div><label for="profileAge">Edad</label><input id="profileAge" type="number" min="12" max="90" value="${profile.age}"></div>
          </div>
          <div class="grid-2">
            <div><label for="profileFrequency">Días por semana</label><input id="profileFrequency" type="number" min="0" max="7" value="${profile.frequency}"></div>
            <div><label for="profileMinutes">Tiempo por sesión</label><input id="profileMinutes" type="number" min="10" max="180" value="${profile.minutes}"></div>
          </div>
          <label>Días que entrenas</label>
          <div class="day-picker" id="profileDays">${dayButtons}</div>
          <div class="grid-2">
            <div><label for="profileKm">Kilómetros de hoy</label><input id="profileKm" type="number" min="0" max="80" step="0.1" value="${profile.kmToday}"></div>
            <div><label for="profileRanToday">¿Entrenaste/corriste hoy?</label><select id="profileRanToday"><option value="no">No</option><option value="si">Sí</option></select></div>
          </div>
          <div class="grid-2">
            <div><label for="profilePreference">Preferencia</label><select id="profilePreference"><option>comida rápida y saludable</option><option>alto en proteína</option><option>sin cocinar mucho</option><option>vegetariano</option></select></div>
            <div><label for="profileGoal">Objetivo</label><select id="profileGoal"><option>volumen</option><option>bajar peso</option><option>resistencia</option><option>salud</option></select></div>
          </div>
          <div class="grid-2">
            <div><label for="profileBreakfast">¿Ya desayunaste?</label><select id="profileBreakfast"><option value="no">No</option><option value="si">Sí</option></select></div>
            <div><label for="profileLunch">¿Ya comiste?</label><select id="profileLunch"><option value="no">No</option><option value="si">Sí</option></select></div>
          </div>
          <div class="grid-2">
            <div><label for="profileLevel">Nivel</label><select id="profileLevel"><option>principiante</option><option>intermedio</option><option>avanzado</option></select></div>
            <div><label for="profileDiet">Dieta</label><select id="profileDiet"><option>normal</option><option>vegetariana</option></select></div>
          </div>
          <label class="switch"><input id="profileInjury" type="checkbox" ${profile.injury ? "checked" : ""}> Tiene lesión o molestia</label>
          <div class="form-actions"><button id="saveProfileDb">Guardar cambios</button></div>
          <p id="profileSaveMessage" style="color:var(--muted);line-height:1.45"></p>
        </article>
        <article class="card">
          <h3>Sesión</h3>
          <p>${session ? "Desconecta esta cuenta de este navegador." : "Entra para guardar tu perfil, racha y platillos."}</p>
          <div class="form-actions">${session ? '<button id="profileLogout" class="secondary">Cerrar sesión</button>' : '<button id="profileLogin" class="secondary">Iniciar sesión</button>'}</div>
        </article>`;
    }

    function bindProfileEditor() {
      const profile = normalizeProfile(getProfile());
      $("profileAvatar").value = profile.avatar;
      $("profileSport").value = normalizeSport(profile.sport);
      $("profilePlace").value = profile.place;
      $("profileEquipment").value = profile.equipment;
      $("profileRanToday").value = profile.ranToday ? "si" : "no";
      $("profilePreference").value = profile.preference;
      $("profileGoal").value = profile.goal;
      $("profileBreakfast").value = profile.breakfastDone ? "si" : "no";
      $("profileLunch").value = profile.lunchDone ? "si" : "no";
      $("profileLevel").value = profile.level;
      $("profileDiet").value = profile.diet;
      document.querySelectorAll("[data-profile-day]").forEach(btn => btn.addEventListener("click", () => btn.classList.toggle("active")));
      $("saveProfileDb")?.addEventListener("click", saveProfileEditor);
      $("profileLogout")?.addEventListener("click", logout);
      $("profileLogin")?.addEventListener("click", () => openSetup("login"));
    }

    function profileEditorDays() {
      const days = [...document.querySelectorAll("[data-profile-day].active")].map(btn => btn.dataset.profileDay);
      return days.length ? days.join(", ") : "lunes, miércoles, viernes";
    }

    function readProfileEditor() {
      return {
        configured: true,
        avatar: $("profileAvatar").value,
        sport: normalizeSport($("profileSport").value),
        place: $("profilePlace").value,
        equipment: $("profileEquipment").value,
        weight: Number($("profileWeight").value || 72),
        frequency: Number($("profileFrequency").value || 3),
        days: profileEditorDays(),
        ranToday: $("profileRanToday").value === "si",
        kmToday: Number($("profileKm").value || 0),
        preference: $("profilePreference").value,
        breakfastDone: $("profileBreakfast").value === "si",
        lunchDone: $("profileLunch").value === "si",
        minutes: Number($("profileMinutes").value || 45),
        age: Number($("profileAge").value || 25),
        level: $("profileLevel").value,
        diet: $("profileDiet").value,
        injury: $("profileInjury").checked,
        goal: $("profileGoal").value
      };
    }

    async function saveProfileEditor() {
      const message = $("profileSaveMessage");
      if (!session) {
        message.textContent = "Inicia sesión para guardar el perfil.";
        return;
      }

      const profile = readProfileEditor();
      message.textContent = "Guardando...";
      try {
        await saveProfileToDatabase(profile, {
          nombre: $("profileName").value.trim(),
          usuario: $("profileUser").value.trim(),
          correo: $("profileEmail").value.trim(),
          telefono: $("profilePhone").value.trim(),
          clave: $("profilePass").value
        });
        saveProfile(profile);
        applyProfileToForm();
        await evaluar(false);
        message.textContent = "Perfil actualizado.";
        renderGeneric("perfil");
        pintarSesion();
      } catch (error) {
        message.textContent = error.message || "No se pudo guardar el perfil.";
      }
    }

    function normalizeProfile(profile) {
      const sport = normalizeSport(profile?.sport || "gimnasio");
      const originalSport = normalizeDayName(profile?.sport || "");
      const sportWasMigrated = originalSport && !["gimnasio", "running", "ciclismo"].includes(originalSport);
      return {
        configured: Boolean(profile?.configured),
        avatar: profile?.avatar || "man",
        sport,
        place: sportWasMigrated ? defaultPlaceForSport(sport) : (profile?.place || defaultPlaceForSport(sport)),
        equipment: sportWasMigrated ? defaultEquipmentForSport(sport) : (profile?.equipment || defaultEquipmentForSport(sport)),
        weight: Number(profile?.weight || 72),
        frequency: Number(profile?.frequency || 3),
        days: profile?.days || "lunes, miércoles, viernes",
        ranToday: Boolean(profile?.ranToday),
        kmToday: Number(profile?.kmToday || 0),
        preference: profile?.preference || "comida rápida y saludable",
        breakfastDone: Boolean(profile?.breakfastDone),
        lunchDone: Boolean(profile?.lunchDone),
        minutes: Number(profile?.minutes || 45),
        age: Number(profile?.age || 25),
        level: profile?.level || "principiante",
        diet: profile?.diet || (profile?.preference === "vegetariano" ? "vegetariana" : "normal"),
        injury: Boolean(profile?.injury),
        goal: profile?.goal || "salud"
      };
    }

    function checkedShoppingItems() {
      return shoppingCheckedCache[localDateId()] || [];
    }

    function normalizeShoppingItem(item) {
      return String(item || "").trim().toLowerCase();
    }

    function shoppingHeadingTitle(value) {
      const heading = String(value || "")
        .replace(/\*\*/g, "")
        .replace(/:$/, "")
        .trim();
      if (!heading) return "";
      if (/^prote[ií]na$/i.test(heading)) return "Proteína";
      if (/^carbohidratos$/i.test(heading)) return "Carbohidratos";
      if (/^verduras(?:\s+y\s+fruta)?$/i.test(heading)) return "Verduras y fruta";
      if (/^fruta$/i.test(heading)) return "Fruta";
      if (/^extras$/i.test(heading)) return "Extras";
      if (/^ingredientes(?:\s+para\s+comprar)?$/i.test(heading)) return "Ingredientes";
      if (/^l[aá]cteos$/i.test(heading)) return "Lácteos";
      if (/^(granos|cereales)$/i.test(heading)) return "Cereales";
      if (/^condimentos$/i.test(heading)) return "Condimentos";
      return "";
    }

    function extractShoppingGroups(text) {
      const source = normalizeAiText(text);
      if (!source.trim()) return [];

      const marker = source.match(/ingredientes(?:\s+para\s+comprar)?\s*:?\s*/i);
      const relevant = marker ? source.slice(marker.index + marker[0].length) : source;
      const stopWords = /^(preparaci[oó]n|modo de preparaci[oó]n|instrucciones|pasos|procedimiento|nota|calor[ií]as|macros|entrenamiento|receta)\b/i;
      const groups = [];
      let current = null;

      const ensureGroup = (title = "Ingredientes") => {
        if (!current || current.title !== title) {
          current = { title, items: [] };
          groups.push(current);
        }
        return current;
      };

      const addItem = (item) => {
        const clean = String(item || "")
          .replace(/\*\*/g, "")
          .replace(/^[-*•\d.)\s]+/, "")
          .trim();
        if (!clean || clean.length < 3) return;
        if (/^(receta|opci[oó]n|desayuno|comida|cena|lunch|snack)\b/i.test(clean)) return;
        (current || ensureGroup()).items.push(clean);
      };

      for (const rawLine of relevant.split("\n")) {
        let line = rawLine.replace(/\*\*/g, "").trim();
        if (!line) continue;
        line = line.replace(/^[-*•\d.)\s]+/, "").trim();
        if (!line) continue;
        if (stopWords.test(line)) break;

        const inlineHeading = line.match(/^([^:]{2,46}):\s*(.+)$/);
        if (inlineHeading) {
          const title = shoppingHeadingTitle(inlineHeading[1]);
          if (title) {
            current = { title, items: [] };
            groups.push(current);
            addItem(inlineHeading[2]);
            continue;
          }
        }

        const standaloneHeading = shoppingHeadingTitle(line);
        if (standaloneHeading) {
          current = { title: standaloneHeading, items: [] };
          groups.push(current);
          continue;
        }

        addItem(line);
      }

      const normalizedGroups = groups
        .map(group => ({
          title: group.title,
          items: [...new Map(group.items.map(item => [normalizeShoppingItem(item), item])).values()]
        }))
        .filter(group => group.items.length);

      if (normalizedGroups.length === 1 && normalizedGroups[0].items.length === 1 && normalizedGroups[0].items[0].includes(",")) {
        normalizedGroups[0].items = normalizedGroups[0].items[0]
          .split(",")
          .map(item => item.trim())
          .filter(item => item.length >= 3);
      }

      return normalizedGroups.slice(0, 8).map(group => ({ ...group, items: group.items.slice(0, 10) }));
    }

    function extractShoppingItems(text) {
      const items = extractShoppingGroups(text).flatMap(group => group.items);
      return [...new Map(items.map(item => [normalizeShoppingItem(item), item])).values()].slice(0, 18);
    }

    function renderShoppingListForDish(dish) {
      const checked = checkedShoppingItems();
      let index = 0;
      const groups = extractShoppingGroups(dish.shoppingList);
      if (!groups.length) {
        return `<div class="recipe-text">${escapeHtml(normalizeAiText(dish.shoppingList))}</div>`;
      }
      return groups.map(group => {
        const items = group.items.map(item => {
          const id = `shop-${dish.key}-${index++}`;
          const checkedKey = `${dish.key}:${normalizeShoppingItem(item)}`;
          const isChecked = checked.includes(checkedKey);
          return `<label class="shopping-item" for="${id}"><input id="${id}" type="checkbox" data-shopping-dish="${escapeHtml(dish.key)}" data-shopping-item="${escapeHtml(item)}" ${isChecked ? "checked" : ""}><span>${escapeHtml(item)}</span></label>`;
        }).join("");
        return `<section class="shopping-group"><h4>${escapeHtml(group.title)}</h4>${items}</section>`;
      }).join("");
    }

    function buildShoppingFromText(text, dayLabel, timeLabel, estado = "Lista creada desde la última receta") {
      const items = extractShoppingItems(text);
      return {
        activa: true,
        estado,
        texto: items.length ? items.map(item => `- ${item}`).join("\n") : "No encontré ingredientes claros en la última receta. Genera una receta nueva o actualiza la lista.",
        items,
        source: "recetas",
        dayLabel,
        timeLabel
      };
    }

    function renderShoppingSection() {
      const meals = recipesFromGeneratedMeals();
      if (!meals.length) {
        return `<div class="zero-state"><div><strong>Todavía no hay platillos del día</strong><p>Cuando el Dashboard termine de generar desayuno, comida, cena y lunch, aparecerán aquí.</p><button class="secondary" data-section-jump="dashboard">Ir al Dashboard</button></div></div>`;
      }

      return `<div class="recipe-grid">${meals.map(renderShoppingMealCard).join("")}</div>`;
    }

    function renderShoppingMealCard(dish) {
      const key = recipeOpenKey(dish);
      const isToday = dish.date === localDateId();
      const canUseTodayActions = isToday && Boolean(resultado);
      const consumed = isToday && hasConsumedMeal(dish.key);
      const hasList = Boolean(String(dish.shoppingList || "").trim());
      const isLoading = loadingShoppingKey === key;
      const isOpen = openedShoppingKey === key && hasList;
      const errorText = shoppingErrors[key] || "";

      return `
        <article class="dish-card recipe-card ${isOpen && !consumed ? "expanded" : ""}">
          <header>
            <div>
              <span class="pill">${escapeHtml(dish.time)}</span>
              <h3>${escapeHtml(dish.name)}</h3>
            </div>
            <span class="ico ${hasList ? "ico-check" : "ico-shop"}"></span>
          </header>
          <p>${escapeHtml(dish.detail)}</p>
          <div class="chips">
            <span class="chip">${escapeHtml(dish.date || "hoy")}</span>
            <span class="chip">${dish.kcal} kcal</span>
            <span class="chip">${dish.protein}P/${dish.carbs}C/${dish.fat}G</span>
          </div>
          ${isLoading ? `<div class="recipe-full">Generando lista...</div>` : errorText ? `<div class="recipe-full">${escapeHtml(errorText)}</div>` : isOpen && !consumed ? `<div class="recipe-full"><div class="shopping-list">${renderShoppingListForDish(dish)}</div></div>` : ""}
          <div class="recipe-actions">
            ${canUseTodayActions ? `<button class="secondary recipe-dish-consumed" data-recipe-key="${key}" ${consumed ? "disabled" : ""}>${consumed ? "Guardado" : "Lo consumí"}</button>` : ""}
            ${canUseTodayActions ? `<button class="secondary recipe-dish-change" data-recipe-key="${key}" ${consumed ? "disabled" : ""}>Cambiar</button>` : ""}
            <button class="secondary shopping-dish-view" data-recipe-key="${key}" ${isLoading || consumed ? "disabled" : ""}>${consumed ? "Consumido" : isLoading ? "Generando..." : hasList && isOpen ? "Ocultar lista" : "Lista"}</button>
          </div>
        </article>
      `;
    }

    function bindShoppingSection() {
      document.querySelectorAll("[data-section-jump]").forEach(btn => btn.addEventListener("click", () => showSection(btn.dataset.sectionJump)));
      const meals = recipesFromGeneratedMeals();

      document.querySelectorAll(".shopping-dish-view").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = meals.find(item => recipeOpenKey(item) === button.dataset.recipeKey);
          if (!dish) return;
          button.disabled = true;
          button.textContent = dish.shoppingList ? "Abriendo..." : "Generando...";
          await showDishShoppingList(dish);
        });
      });

      document.querySelectorAll(".recipe-dish-consumed").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = meals.find(item => recipeOpenKey(item) === button.dataset.recipeKey);
          if (!dish) return;
          button.disabled = true;
          button.textContent = "Guardando...";
          await logMealConsumed(dish);
          if (section === "compras") {
            $("genericContent").innerHTML = renderShoppingSection();
            bindShoppingSection();
            bindAssistantButtons();
          }
        });
      });

      document.querySelectorAll(".recipe-dish-change").forEach(button => {
        button.addEventListener("click", async () => {
          const dish = meals.find(item => recipeOpenKey(item) === button.dataset.recipeKey);
          if (!dish) return;
          button.disabled = true;
          button.textContent = "Cambiando...";
          await changeDishWithAi(dish);
          await loadGeneratedMealHistory();
          await loadRecipeMealHistory();
          if (section === "compras") {
            $("genericContent").innerHTML = renderShoppingSection();
            bindShoppingSection();
            bindAssistantButtons();
          }
        });
      });

      document.querySelectorAll("[data-shopping-item]").forEach(input => {
        input.addEventListener("change", () => {
          const checked = new Set(checkedShoppingItems());
          const item = `${input.dataset.shoppingDish}:${normalizeShoppingItem(input.dataset.shoppingItem)}`;
          if (input.checked) checked.add(item);
          else checked.delete(item);
          shoppingCheckedCache[localDateId()] = [...checked];
          saveAppState("shoppingChecked", shoppingCheckedCache);
          if (section === "compras") {
            $("genericContent").innerHTML = renderShoppingSection();
            bindShoppingSection();
            bindAssistantButtons();
          }
        });
      });
      bindAssistantButtons();
    }

    function localDateId(date = new Date()) {
      const copy = new Date(date.getTime() - date.getTimezoneOffset() * 60000);
      return copy.toISOString().slice(0, 10);
    }

    async function refreshIfDateChanged() {
      const today = localDateId();
      if (!currentDateMarker) {
        currentDateMarker = today;
        return;
      }
      if (today === currentDateMarker) return;
      currentDateMarker = today;
      if (!session || session.rol === "admin" || !getProfile()?.configured) return;
      mealLogs = [];
      exerciseLogs = [];
      generatedWorkoutHistory = [];
      generatedMealHistory = [];
      recipeMealHistory = [];
      recipeHistory = [];
      generatedDishSyncKeys = new Set();
      generatedWorkoutSyncKeys = new Set();
      streakData = null;
      delete smartSections.dailyDishAiLoading;
      await evaluar(false);
      if (section && section !== "dashboard") {
        showSection(section);
      }
    }

    function currentDayLabel(date = new Date()) {
      return date.toLocaleDateString("es-MX", { weekday: "long" }).toLowerCase();
    }

    function normalizeDayName(value) {
      return String(value || "").trim().toLowerCase().normalize("NFD").replace(/[\u0300-\u036f]/g, "");
    }

    function selectedTrainingDays(profile = getProfile()) {
      return String(profile?.days || "")
        .split(",")
        .map(day => day.trim())
        .filter(Boolean);
    }

    function weekDayIndex(day) {
      const normalized = normalizeDayName(day);
      return ["lunes", "martes", "miercoles", "jueves", "viernes", "sabado", "domingo"].indexOf(normalized);
    }

    function orderedTrainingDays(profile = getProfile()) {
      const seen = new Set();
      return selectedTrainingDays(profile)
        .filter(day => {
          const key = normalizeDayName(day);
          if (!key || seen.has(key)) return false;
          seen.add(key);
          return true;
        })
        .sort((a, b) => weekDayIndex(a) - weekDayIndex(b));
    }

    function todayTrainingStatus(profile = getProfile()) {
      const label = currentDayLabel();
      const orderedDays = orderedTrainingDays(profile);
      const selected = orderedDays.map(normalizeDayName);
      const trainingIndex = selected.indexOf(normalizeDayName(label));
      return {
        label,
        isSelected: trainingIndex >= 0,
        days: orderedDays,
        trainingIndex,
        trainingCount: orderedDays.length
      };
    }

    function exerciseDoneLogs() {
      return (exerciseLogs || []).filter(item => item.done);
    }

    function activitySummary() {
      const profile = getProfile();
      const today = localDateId();
      const weekStart = new Date();
      weekStart.setHours(0, 0, 0, 0);
      weekStart.setDate(weekStart.getDate() - 6);
      const logs = exerciseDoneLogs();
      const todayLogs = logs.filter(entry => entry.date === today);
      const weekLogs = logs.filter(entry => new Date(`${entry.date}T00:00:00`) >= weekStart);
      const grouped = new Map();
      for (const entry of logs) {
        const key = entry.date;
        const current = grouped.get(key) || { date: key, dayLabel: currentDayLabel(new Date(`${key}T12:00:00`)), sport: entry.sport || profile?.sport || "gimnasio", km: 0, minutes: 0, calories: 0, muscleScore: 0, sessions: 0 };
        current.km += Number(entry.kilometers || 0);
        current.minutes += Number(entry.durationMinutes || 0);
        current.calories += Number(entry.calories || 0);
        current.muscleScore += Number(entry.muscleScore || 0);
        current.sessions += 1;
        grouped.set(key, current);
      }
      const entries = [...grouped.values()].sort((a, b) => String(b.date).localeCompare(String(a.date)));
      const loggedTodayKm = todayLogs.reduce((sum, entry) => sum + Number(entry.kilometers || 0), 0);
      const profileKm = loggedTodayKm > 0 ? 0 : Number(profile?.kmToday || 0);
      const todayKm = loggedTodayKm + profileKm;
      const weekKm = weekLogs.reduce((sum, entry) => sum + Number(entry.kilometers || 0), 0) + profileKm;
      const weekMinutes = weekLogs.reduce((sum, entry) => sum + Number(entry.durationMinutes || 0), 0);
      return {
        today,
        todayKm,
        weekKm,
        weekMinutes,
        totalKm: logs.reduce((sum, entry) => sum + Number(entry.kilometers || 0), 0),
        calories: logs.reduce((sum, entry) => sum + Number(entry.calories || 0), 0),
        muscleScore: logs.reduce((sum, entry) => sum + Number(entry.muscleScore || 0), 0),
        sessions: logs.length,
        entries
      };
    }

    function activityHistoryText() {
      const entries = activitySummary().entries.slice(0, 7);
      if (!entries.length) return "Sin registros de actividad guardados.";
      return entries.map(entry => `${entry.date} (${entry.dayLabel || ""}): ${Number(entry.km || 0).toFixed(1)} km, ${Number(entry.minutes || 0)} min, ${Number(entry.calories || 0)} kcal, ${entry.sport || "actividad"}`).join("\n");
    }

    function renderActivityTracker() {
      const profile = normalizeProfile(getProfile());
      const summary = activitySummary();
      const status = todayTrainingStatus(profile);
      const days = status.days.length ? status.days : ["sin días seleccionados"];
      const sport = normalizeSport(profile.sport);
      const logs = exerciseDoneLogs();
      const cards = progressMetricCards(sport, summary);
      const rows = logs.slice(0, 10).map(entry => `
        <article class="card stat">
          <strong>${Number(entry.calories || 0)} kcal</strong>
          <span>${escapeHtml(entry.date)} · ${escapeHtml(entry.title)} · ${Number(entry.kilometers || 0).toFixed(1)} km · músculo ${Number(entry.muscleScore || 0).toFixed(1)}</span>
        </article>`).join("") || '<div class="zero-state">Aún no hay métricas. Marca Lo hice en Dashboard o Entrenamientos para empezar a sumar.</div>';

      return `
        <article class="card">
          <h3>Progreso de ${escapeHtml(sport)}</h3>
          <p>Hoy es ${escapeHtml(status.label)}. ${status.isSelected ? "Está dentro de tus días de entrenamiento." : "No está dentro de tus días de entrenamiento; puedes registrar movimiento opcional si lo haces."}</p>
          <div class="chips">${days.map(day => `<span class="chip">${escapeHtml(day)}</span>`).join("")}</div>
          <p style="margin-top:12px">Las métricas se suman automáticamente cuando marcas un ejercicio como hecho.</p>
        </article>
        <section class="progress-grid">${cards.map(card => `
          <article class="card stat metric-card">
            <strong>${escapeHtml(card.value)}</strong>
            <span>${escapeHtml(card.label)}</span>
            <small>${escapeHtml(card.detail)}</small>
          </article>`).join("")}</section>
        <article class="card">
          <h3>Últimos ejercicios registrados</h3>
          <section class="progress-grid" style="margin-top:12px">${rows}</section>
        </article>`;
    }

    function bindActivityTracker() {
      bindAssistantButtons();
    }

    function progressMetricCards(sport, summary) {
      const totalCalories = Number(summary.calories || 0);
      const totalKm = Number(summary.totalKm || 0);
      const weekKm = Number(summary.weekKm || 0);
      const muscle = Number(summary.muscleScore || 0);
      const minutes = Number(summary.weekMinutes || 0);
      const sessions = Number(summary.sessions || 0);
      if (sport === "running") {
        return [
          { value: `${totalKm.toFixed(1)} km`, label: "Kilómetros acumulados", detail: `${weekKm.toFixed(1)} km en los últimos 7 días` },
          { value: `${totalCalories} kcal`, label: "Calorías quemadas", detail: "Calculadas con tus bloques marcados" },
          { value: `${muscle.toFixed(1)} pts`, label: "Músculo ganado estimado", detail: "Soporte de piernas y core" },
          { value: `${sessions}`, label: "Bloques hechos", detail: `${minutes} min en los últimos 7 días` }
        ];
      }
      if (sport === "ciclismo") {
        return [
          { value: `${totalKm.toFixed(1)} km`, label: "Kilómetros rodados", detail: `${weekKm.toFixed(1)} km en los últimos 7 días` },
          { value: `${totalCalories} kcal`, label: "Calorías quemadas", detail: "Estimadas por duración e intensidad" },
          { value: `${muscle.toFixed(1)} pts`, label: "Músculo ganado estimado", detail: "Pierna, glúteo y core" },
          { value: `${sessions}`, label: "Bloques hechos", detail: `${minutes} min en los últimos 7 días` }
        ];
      }
      return [
        { value: `${totalCalories} kcal`, label: "Calorías quemadas", detail: "Suma de fuerza, cardio y movilidad hechos" },
        { value: `${muscle.toFixed(1)} pts`, label: "Músculo ganado estimado", detail: "Estímulo de los bloques de gimnasio" },
        { value: `${sessions}`, label: "Bloques hechos", detail: "Ejercicios marcados como Lo hice" },
        { value: `${minutes} min`, label: "Minutos entrenados", detail: "Total de los últimos 7 días" }
      ];
    }

    function renderTrainingSection() {
      const plan = currentWorkoutPlan();
      const activity = activitySummary();
      const profile = normalizeProfile(getProfile());
      const timing = plan.timing || workoutTimingForPlan(plan, profile, activity);
      ensureTodayWorkoutSaved(plan);
      return `
        <article class="card">
          <h3>Rutina de hoy</h3>
          <p>${escapeHtml(plan.intro)} Horario recomendado: empieza a las ${escapeHtml(timing.start)} dentro de la ventana ${escapeHtml(timing.window)}. ${escapeHtml(timing.reason)}</p>
          <div class="chips">
            <span class="chip">${escapeHtml(plan.sportLabel)}</span>
            <span class="chip">${escapeHtml(plan.dayLabel)}</span>
            <span class="chip">${plan.minutes} min</span>
            <span class="chip">${escapeHtml(profile.level || "principiante")}</span>
            <span class="chip">${activity.todayKm.toFixed(1)} km hoy</span>
            <span class="chip">inicio ${escapeHtml(timing.start)}</span>
            <span class="chip">${escapeHtml(timing.window)}</span>
          </div>
          <div class="routine-text">${escapeHtml(plan.routineText || "").replaceAll("\n", "<br>")}</div>
        </article>
        <section class="progress-grid">${plan.items.map((item, index) => renderDetailedTrainingCard(item, index, plan, timing)).join("")}</section>
        <article class="card">
          <h3>Cierre recomendado</h3>
          <p>${plan.mode === "día libre" ? "Mantén todo cómodo. Si sientes cansancio acumulado, cambia cualquier bloque por caminata suave y movilidad." : "Termina con respiración lenta, hidratación y movilidad suave. La rutina debe sentirse exigente, no destructiva."} Evita intensidad fuerte si ya estás a menos de 90 minutos de dormir.</p>
          <div class="chips"><span class="chip">sin prisa</span><span class="chip">técnica limpia</span><span class="chip">sin dolor</span><span class="chip">digestión lista</span></div>
        </article>`;
    }

    function renderDetailedTrainingCard(item, index, plan, timing) {
      return `
        <article class="card">
          <h3>${escapeHtml(item.title)}</h3>
          <p>${escapeHtml(item.detail)}</p>
          <div class="chips">
            <span class="chip">${escapeHtml(item.type || "Ejercicio")}</span>
            <span class="chip">${escapeHtml(item.metric || `${plan.minutes} min`)}</span>
            <span class="chip">${escapeHtml(item.start)} - ${escapeHtml(item.end)}</span>
            <span class="chip">${escapeHtml(plan.mode)}</span>
          </div>
          ${renderWorkoutGuide(item)}
          ${renderExerciseActions(item, index, "entrenamientos")}
        </article>`;
    }

    function detailedTrainingInstructions(item, index, plan, timing) {
      const title = normalizeDayName(item.title);
      const metric = item.metric || `${plan.minutes} min`;
      const intensity = plan.mode === "día libre" ? "suave, respirando cómodo" : "controlado, dejando 1 o 2 repeticiones en reserva";
      const schedule = `Horario sugerido: ${item.start} a ${item.end}.\nVentana del día: ${timing.window}.\n`;
      if (title.includes("calentamiento") || item.type === "Calentar") {
        return `${schedule}Calentamiento:\n- Empieza muy suave durante 2 minutos.\n- Sube poco a poco hasta sentir calor corporal.\n- Mantén articulaciones libres, sin rebotes bruscos.\nDuración: ${metric}.`;
      }
      if (title.includes("sentadilla")) {
        return `${schedule}Cómo hacerlo:\n- Pies al ancho de hombros, abdomen firme.\n- Baja controlado hasta donde mantengas espalda neutra.\n- Sube empujando el piso, sin rebotar.\nDescanso: 45 a 60 s si divides las ${metric}.`;
      }
      if (title.includes("lagartija")) {
        return `${schedule}Cómo hacerlo:\n- Manos debajo de hombros y cuerpo en línea.\n- Baja controlado, codos cerca del cuerpo.\n- Si cuesta, apoya rodillas o manos en una superficie alta.\nDescanso: 45 a 75 s si divides las ${metric}.`;
      }
      if (title.includes("cardio") || title.includes("trote") || title.includes("caminata") || title.includes("rodaje")) {
        return `${schedule}Cómo hacerlo:\n- Ritmo ${intensity}.\n- Debes poder hablar frases cortas.\n- Si sube demasiado la respiración, baja velocidad o camina.\nCierre: 3 a 5 min muy suave.`;
      }
      if (title.includes("movilidad") || title.includes("descarga") || title.includes("flexibilidad")) {
        return `${schedule}Cómo hacerlo:\n- Mantén cada posición 20 a 40 s.\n- Busca tensión cómoda, nunca dolor.\n- Prioriza hombros, columna, cadera y tobillos.\nCierre: respiración nasal lenta.`;
      }
      if (title.includes("core") || title.includes("plancha") || title.includes("linea")) {
        return `${schedule}Cómo hacerlo:\n- Abdomen firme y respiración controlada.\n- Evita arquear la espalda baja.\n- Corta la serie antes de perder técnica.\nDescanso: 40 a 60 s entre rondas.`;
      }
      return `${schedule}Cómo hacerlo:\n- Ejecuta el bloque ${intensity}.\n- Prioriza técnica limpia sobre velocidad.\n- Descansa 45 a 90 s según respiración.\n- Si aparece dolor, cambia por movilidad suave.`;
    }

    function workoutTimingForPlan(plan, profile, activity) {
      const sport = normalizeSport(profile?.sport || plan.sportLabel || "gimnasio");
      const recovery = plan.mode === "día libre";
      if (recovery) {
        if (sport.includes("run") || sport.includes("carrera")) {
          return { start: activity.todayKm > 0 ? "18:30" : "07:30", window: activity.todayKm > 0 ? "18:00-19:30" : "06:30-09:00", reason: "En día libre de runner conviene hacerlo fresco y suave; si ya corriste, déjalo para una caminata ligera por la tarde." };
        }
        if (sport.includes("cicl")) {
          return { start: activity.todayKm > 0 ? "18:00" : "08:00", window: activity.todayKm > 0 ? "17:30-19:00" : "07:00-09:30", reason: "El rodaje opcional debe sentirse fácil y no competir con la recuperación." };
        }
        return { start: "18:00", window: "17:00-19:30", reason: "Para fuerza o movilidad ligera, tarde temprana ayuda a moverte sin acercarte demasiado a la hora de dormir." };
      }
      if (sport.includes("run") || sport.includes("carrera")) {
        return { start: "07:00", window: "06:30-09:00", reason: "Para correr suele convenir una ventana fresca; si no puedes, usa 18:00-19:30 y baja intensidad si estás cansado." };
      }
      if (sport.includes("cicl")) {
        return { start: "07:30", window: "07:00-09:30", reason: "Ciclismo trabaja bien temprano por temperatura y seguridad; alternativa útil: 17:30-19:00." };
      }
      return { start: "18:00", window: "16:30-19:30", reason: "Para gimnasio/fuerza, tarde o inicio de noche suele funcionar bien por rendimiento y flexibilidad; termina lejos de dormir." };
    }

    function scheduleWorkoutItems(items, startTime) {
      let cursor = parseClockMinutes(startTime);
      return items.map((item, index) => {
        const duration = estimatedBlockMinutes(item, index);
        const start = formatClockMinutes(cursor);
        const end = formatClockMinutes(cursor + duration);
        cursor += duration + (index < items.length - 1 ? 3 : 0);
        return { ...item, start, end, duration };
      });
    }

    function estimatedBlockMinutes(item, index) {
      const metric = normalizeDayName(item.metric || "");
      const title = normalizeDayName(item.title || "");
      const range = metric.match(/(\d+)\s*-\s*(\d+)\s*min/);
      if (range) return Math.round((Number(range[1]) + Number(range[2])) / 2);
      const minutes = metric.match(/(\d+)\s*min/);
      if (minutes) return Number(minutes[1]);
      if (metric.includes("30 reps")) return 7;
      if (metric.includes("20 reps")) return 6;
      if (metric.includes("4 x 4")) return 22;
      if (metric.includes("6 x 2")) return 24;
      if (metric.includes("6 x 12")) return 12;
      if (metric.includes("rondas")) return title.includes("core") ? 10 : 14;
      if (metric.includes("intentos")) return 12;
      if (metric.includes("hoy")) return 5;
      return index === 0 ? 8 : 12;
    }

    function parseClockMinutes(value) {
      const match = String(value || "18:00").match(/(\d{1,2}):(\d{2})/);
      if (!match) return 18 * 60;
      return (Number(match[1]) * 60) + Number(match[2]);
    }

    function formatClockMinutes(total) {
      const minutes = ((total % 1440) + 1440) % 1440;
      const h = Math.floor(minutes / 60);
      const m = minutes % 60;
      return `${String(h).padStart(2, "0")}:${String(m).padStart(2, "0")}`;
    }

    function renderWeeklyTraining(text) {
      const days = ["lunes", "martes", "miércoles", "jueves", "viernes", "sábado", "domingo"];
      const normalized = String(text || "").replaceAll("\r", "");
      const sections = [];
      let current = null;
      for (const line of normalized.split("\n")) {
        const clean = line.replace(/^#+\s*/, "").replace(/\*\*/g, "").trim();
        const match = clean.match(/^(lunes|martes|mi[eé]rcoles|jueves|viernes|s[aá]bado|domingo)\b[:.\-\s]*/i);
        if (match) {
          current = { day: match[1].toLowerCase().replace("miercoles", "miércoles").replace("sabado", "sábado"), lines: [] };
          const rest = clean.slice(match[0].length).trim();
          if (rest) current.lines.push(rest);
          sections.push(current);
        } else if (current && clean) {
          current.lines.push(clean.replace(/^[-*•]\s*/, ""));
        }
      }

      if (!sections.length) {
        return `<div class="code" style="margin-top:12px">${escapeHtml(text)}</div>`;
      }

      return `<section class="progress-grid" style="margin-top:12px">${days.map(day => {
        const section = sections.find(item => normalizeDayName(item.day) === normalizeDayName(day));
        const body = section?.lines?.length ? section.lines.join("<br>") : "Descanso o recuperación según carga.";
        return `<article class="card stat"><strong>${day[0].toUpperCase() + day.slice(1)}</strong><span>${escapeHtml(body).replaceAll("&lt;br&gt;", "<br>")}</span></article>`;
      }).join("")}</section>`;
    }

    function bindTrainingButtons() {
      document.querySelectorAll(".training-query").forEach(button => {
        button.onclick = () => askTrainingAssistant(button.dataset.trainingType);
      });
      bindExerciseButtons();
      bindAssistantButtons();
    }

    async function askTrainingAssistant(type) {
      if (!resultado) {
        applyProfileToForm();
        await evaluar(false);
      }
      const profile = getProfile();
      const now = new Date();
      const dayLabel = now.toLocaleDateString("es-MX", { weekday: "long" });
      const timeLabel = now.toLocaleTimeString("es-MX", { hour: "2-digit", minute: "2-digit" });
      const activity = activitySummary();
      const dayStatus = todayTrainingStatus(profile);
      const instruction = type === "week"
        ? "Genera una rutina SEMANAL real separada obligatoriamente por: Lunes, Martes, Miércoles, Jueves, Viernes, Sábado y Domingo. En cada día incluye calentamiento, bloque principal y cierre. Respeta los días seleccionados por el usuario; en días no seleccionados pon descanso activo o movilidad. No escribas solo títulos."
        : "Genera SOLO la rutina de HOY. Incluye calentamiento, bloque principal con ejercicios/series/tiempo, enfriamiento y una nota de seguridad. Si hoy no está seleccionado como entrenamiento, da recuperación activa breve. No escribas solo un título.";
      const recommendations = [
        ...(resultado?.recomendaciones || []),
        instruction,
        `Día actual: ${dayLabel}`,
        `Hora actual: ${timeLabel}`,
        `Hoy está seleccionado para entrenar: ${dayStatus.isSelected ? "sí" : "no"}`,
        `Días seleccionados: ${profile?.days || "no definido"}`,
        `Deporte: ${profile?.sport || "gimnasio"}`,
        `Objetivo: ${profile?.goal || resultado.usuario.objetivo}`,
        `Nivel: ${resultado.usuario.nivel}`,
        `Lugar: ${resultado.usuario.lugar}`,
        `Equipo: ${resultado.usuario.equipo}`,
        `Tiempo por sesión: ${profile?.minutes || resultado.usuario.minutos} minutos`,
        `Kilómetros de hoy: ${activity.todayKm.toFixed(1)} km`,
        `Kilómetros últimos 7 días: ${activity.weekKm.toFixed(1)} km`,
        `Minutos últimos 7 días: ${activity.weekMinutes} min`,
        `Historial reciente:\n${activityHistoryText()}`
      ];
      const target = type === "week" ? "entrenoSemana" : "entrenoHoy";
      smartSections[target] = {
        activa: false,
        estado: "Consultando...",
        texto: type === "week" ? "Generando semana por días..." : "Generando rutina de hoy...",
        dayLabel,
        timeLabel,
        loading: true
      };
      renderGeneric("entreno");

      let data;
      try {
        data = await requestAiPlan({ usuario: resultado.usuario, recomendaciones: recommendations });
      } catch (error) {
        data = {
          activa: false,
          estado: "No generado.",
          texto: error.message || "No se pudo generar la respuesta."
        };
      }

      smartSections[target] = { ...data, dayLabel, timeLabel };
      smartSections.entreno = smartSections[target];
      saveSmartSections();
      if (section === "entreno") {
        renderGeneric("entreno");
      }
    }

    function bindAssistantButtons() {
      document.querySelectorAll(".ai-query").forEach(button => {
        button.onclick = () => askSectionAssistant(button.dataset.aiSection);
      });
    }

    async function loadAppStateFromDatabase() {
      smartSections = {};
      chatHistory = [];
      shoppingCheckedCache = {};
      if (!session) return;
      try {
        const response = await fetch("/api/app-state", { headers: authHeaders() });
        if (!response.ok) return;
        const entries = await response.json();
        for (const entry of entries) {
          let value = null;
          try {
            value = JSON.parse(entry.json);
          } catch {
            value = null;
          }
          if (entry.key === "smartSections") smartSections = value && typeof value === "object" ? value : {};
          if (entry.key === "chatHistory") chatHistory = Array.isArray(value) ? value : [];
          if (entry.key === "shoppingChecked") shoppingCheckedCache = value && typeof value === "object" ? value : {};
        }
        delete smartSections.dailyDishAiLoading;
      } catch {
      }
    }

    async function saveAppState(key, value) {
      if (!session) return false;
      try {
        const response = await fetch("/api/app-state", {
          method: "PUT",
          headers: authHeaders({ "Content-Type": "application/json" }),
          body: JSON.stringify({ key, value })
        });
        return response.ok;
      } catch {
        return false;
      }
    }

    function saveSmartSections() {
      const cleanSections = { ...smartSections };
      delete cleanSections.dailyDishAiLoading;
      saveAppState("smartSections", cleanSections);
    }

    function getProfile() {
      return profileCache;
    }

    function saveProfile(profile) {
      profileCache = normalizeProfile(profile);
    }

    function authHeaders(extra = {}) {
      return { ...extra };
    }

    function parseProfileJson(value) {
      if (!value) return null;
      try {
        return JSON.parse(value);
      } catch {
        return null;
      }
    }

    async function loadProfileFromDatabase() {
      let response;
      try {
        response = await fetch("/api/profile", { headers: authHeaders() });
      } catch {
        return null;
      }
      if (response.status === 401) {
        session = null;
        profileCache = null;
        sessionExpired = false;
        return null;
      }
      if (!response.ok) return null;
      sessionExpired = false;
      const data = await response.json();
      session = { autenticado: true, token: "", nombre: data.nombre, usuario: data.usuario, rol: data.rol, correo: data.correo, telefono: data.telefono };
      const profile = parseProfileJson(data.perfilJson);
      if (profile) {
        saveProfile(normalizeProfile(profile));
      } else {
        profileCache = null;
      }
      return profile;
    }

    async function saveProfileToDatabase(profile, account = {}) {
      if (!session) return null;
      const response = await fetch("/api/profile", {
        method: "PUT",
        headers: authHeaders({ "Content-Type": "application/json" }),
        body: JSON.stringify({
          nombre: account.nombre || session.nombre,
          usuario: account.usuario || session.usuario,
          correo: account.correo ?? session.correo ?? "",
          telefono: account.telefono ?? session.telefono ?? "",
          clave: account.clave || "",
          perfil: normalizeProfile(profile)
        })
      });
      const data = await response.json().catch(() => null);
      if (!response.ok) {
        throw new Error(data?.mensaje || "No se pudo guardar el perfil.");
      }
      session = { autenticado: true, token: "", nombre: data.nombre, usuario: data.usuario, rol: data.rol, correo: data.correo, telefono: data.telefono };
      const savedProfile = parseProfileJson(data.perfilJson) || normalizeProfile(profile);
      saveProfile(savedProfile);
      return savedProfile;
    }

    function openSetup(mode) {
      $("setupModal").classList.add("open");
      $("setupRegister").classList.toggle("hidden", mode !== "register");
      $("setupLogin").classList.toggle("hidden", mode !== "login");
      $("setupProfile").classList.toggle("hidden", mode !== "profile");
      $("setupStepTitle").textContent = mode === "register" ? "Crea tu cuenta para vincular datos" : mode === "login" ? "Inicia sesión" : "Primera config";
      $("setupText").textContent = mode === "register"
        ? "El dashboard se activa cuando guardes tu perfil. Crea una cuenta para vincular tus datos."
        : mode === "login"
          ? "Accede a tu perfil o entra como administrador."
          : "Completa estos datos para desbloquear la app y guardar tu perfil.";
    }

    function proximamente(event) {
      event.preventDefault();
      $("setupMessage").textContent = "Google/Apple: próximamente. Usa registro con cuenta por ahora.";
    }

    async function modalRegister() {
      const response = await fetch("/api/auth/register", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ nombre: $("modalName").value, usuario: $("modalUser").value, clave: $("modalPass").value, correo: $("modalEmail").value, telefono: $("modalPhone").value })
      });
      const data = await response.json().catch(() => null);
      if (!response.ok) {
        $("setupMessage").textContent = data?.mensaje || "No se pudo registrar.";
        return;
      }
      session = { autenticado: true, token: "", nombre: data.nombre, usuario: data.usuario, rol: data.rol, correo: data.correo, telefono: data.telefono };
      sessionExpired = false;
      smartSections = {};
      chatHistory = [];
      adminConsoleHistory = [];
      shoppingCheckedCache = {};
      mealLogs = [];
      exerciseLogs = [];
      generatedWorkoutHistory = [];
      generatedMealHistory = [];
      recipeMealHistory = [];
      recipeHistory = [];
      openedRecipeKey = "";
      loadingRecipeKey = "";
      openedShoppingKey = "";
      loadingShoppingKey = "";
      recipeErrors = {};
      shoppingErrors = {};
      generatedDishSyncKeys = new Set();
      generatedWorkoutSyncKeys = new Set();
      streakData = null;
      $("setupMessage").textContent = "Cuenta creada. Ahora configura deporte y métricas.";
      pintarSesion();
      openSetup("profile");
    }

    async function guardarSetup() {
      const profile = {
        configured: true,
        avatar: activeAvatar,
        sport: normalizeSport($("setupSport").value),
        place: defaultPlaceForSport($("setupSport").value),
        equipment: defaultEquipmentForSport($("setupSport").value),
        weight: Number($("setupWeight").value || 72),
        frequency: Number($("setupFrequency").value || 3),
        days: selectedDays(),
        ranToday: $("setupRun").value === "si",
        kmToday: Number($("setupKm").value || 0),
        preference: $("setupPreference").value,
        breakfastDone: $("setupBreakfast").value === "si",
        lunchDone: $("setupLunch").value === "si",
        minutes: Number($("setupMinutes").value || 45),
        age: Number($("setupAge").value || 25),
        level: "principiante",
        diet: $("setupPreference").value === "vegetariano" ? "vegetariana" : "normal",
        injury: false,
        goal: $("setupGoal").value
      };
      saveProfile(profile);
      if (session) {
        try {
          await saveProfileToDatabase(profile);
        } catch (error) {
          $("setupMessage").textContent = `No se pudo guardar el perfil: ${error.message}`;
          return;
        }
      } else {
        $("setupMessage").textContent = "Inicia sesión para guardar el perfil.";
        openSetup("login");
        return;
      }
      smartSections = {};
      saveSmartSections();
      $("objetivo").value = profile.goal;
      $("nombre").value = session?.nombre || $("nombre").value || "Invitado";
      $("setupModal").classList.remove("open");
      pintarSesion();
      applyProfileToForm();
      await evaluar(true);
    }

    async function requestAiPlan(payload, timeoutMs = AI_TIMEOUT_MS) {
      return requestAiEndpoint("/api/ia/plan", payload, timeoutMs);
    }

    async function requestRecipePlan(payload, timeoutMs = RECIPE_TIMEOUT_MS) {
      return requestAiEndpoint("/api/ia/receta", payload, timeoutMs);
    }

    async function requestFullRecipePlan(payload, timeoutMs = RECIPE_TIMEOUT_MS) {
      return requestAiEndpoint("/api/ia/receta", payload, timeoutMs);
    }

    async function requestShoppingPlan(payload, timeoutMs = RECIPE_TIMEOUT_MS) {
      return requestAiEndpoint("/api/ia/compras", payload, timeoutMs);
    }

    async function requestExerciseMetricsPlan(payload, timeoutMs = EXERCISE_TIMEOUT_MS) {
      return requestAiEndpoint("/api/ia/ejercicio", payload, timeoutMs);
    }

    async function requestWorkoutDetailsPlan(payload, timeoutMs = EXERCISE_TIMEOUT_MS) {
      return requestAiEndpoint("/api/ia/rutina-detalles", payload, timeoutMs);
    }

    async function requestDishPlan(payload, timeoutMs = DISH_TIMEOUT_MS) {
      return requestAiEndpoint("/api/ia/platillo", payload, timeoutMs);
    }

    async function requestAiEndpoint(path, payload, timeoutMs = AI_TIMEOUT_MS) {
      const controller = new AbortController();
      const timeout = window.setTimeout(() => controller.abort(), timeoutMs);
      try {
        const response = await fetch(path, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(payload),
          signal: controller.signal
        });
        const raw = await response.text();
        let data = null;
        if (raw) {
          try {
            data = JSON.parse(raw);
          } catch {
            throw new Error(`Respuesta no válida del servidor (${response.status}).`);
          }
        }
        if (!response.ok) {
          throw new Error(data?.detail || data?.title || data?.estado || data?.mensaje || `Error HTTP ${response.status}.`);
        }
        if (!data || typeof data.texto !== "string" || typeof data.estado !== "string") {
          throw new Error("La respuesta llegó incompleta.");
        }
        return data;
      } catch (error) {
        if (error.name === "AbortError") throw new Error("Tardó demasiado.");
        throw error;
      } finally {
        window.clearTimeout(timeout);
      }
    }

    async function pedirIaSetup() {
      $("setupMessage").textContent = navigator.onLine ? "Preparando preguntas de configuración..." : "Sin internet: completa el formulario y guarda cuando vuelva la conexión.";
      const fakeUser = {
        nombre: session?.nombre || "Invitado",
        objetivo: $("setupGoal").value,
        nivel: "principiante",
        dieta: "normal",
        lesion: false,
        lugar: defaultPlaceForSport($("setupSport").value),
        minutos: Math.max(25, Number($("setupFrequency").value || 3) * 12),
        equipo: defaultEquipmentForSport($("setupSport").value),
        edad: 25
      };
      try {
        const data = await requestAiPlan({ usuario: fakeUser, recomendaciones: ["Ayuda para configurar deporte, objetivo, frecuencia, peso y carrera del día. Responde breve."] });
        $("setupMessage").textContent = `${data.estado} ${data.texto}`;
      } catch (error) {
        $("setupMessage").textContent = `No se pudo generar la ayuda. Puedes completar el formulario manualmente y guardar. ${error.message}`;
      }
    }

    function selectedDays() {
      const days = [...document.querySelectorAll("#setupDays button.active")].map(btn => btn.dataset.day);
      return days.length ? days.join(", ") : "lunes, miércoles, viernes";
    }

    async function askSectionAssistant(key) {
      if (!resultado) {
        applyProfileToForm();
        await evaluar(false);
      }
      const profile = getProfile();
      const now = new Date();
      const dayLabel = now.toLocaleDateString("es-MX", { weekday: "long" });
      const timeLabel = now.toLocaleTimeString("es-MX", { hour: "2-digit", minute: "2-digit" });
      const activity = activitySummary();
      const dayStatus = todayTrainingStatus(profile);
      const sectionInstructions = {
        dashboard: "Genera un plan real de hoy con comida, hidratación y entrenamiento/recuperación según el día actual, kilómetros acumulados y si hoy está seleccionado como día de entrenamiento.",
        plan: "Genera un plan nutricional real del día por horarios, considerando si ya desayunó o comió, kilómetros de hoy y carga de la semana.",
        recetas: "Genera SOLO UNA receta concreta para este momento del día con ingredientes, cantidades simples y preparación breve. Incluye una sección final llamada INGREDIENTES PARA COMPRAR.",
        compras: "Revisa la última receta generada y devuelve SOLO una lista de ingredientes para comprar, un ingrediente por línea, con cantidad si existe. No repitas preparación ni pasos.",
        entreno: "Genera un plan semanal real, día por día de lunes a domingo. Respeta los días seleccionados por el usuario, marca descanso/recuperación en los demás y ajusta por los kilómetros ya acumulados."
      };
      const recommendations = [
        ...(resultado?.recomendaciones || []),
        `Sección solicitada: ${key}`,
        sectionInstructions[key] || "Genera una recomendación personalizada.",
        `Día actual: ${dayLabel}`,
        `Hora actual: ${timeLabel}`,
        `Deporte: ${profile?.sport || "gimnasio"}`,
        `Días de entrenamiento: ${profile?.days || "no definido"}`,
        `Hoy está seleccionado para entrenar: ${dayStatus.isSelected ? "sí" : "no"}`,
        `Tiempo por sesión: ${profile?.minutes || 30} minutos`,
        `Preferencia: ${profile?.preference || "comida rápida y saludable"}`,
        `Actividad de hoy: ${activity.todayKm.toFixed(1)} km`,
        `Kilómetros últimos 7 días: ${activity.weekKm.toFixed(1)} km`,
        `Minutos últimos 7 días: ${activity.weekMinutes} min`,
        `Historial reciente de actividad:\n${activityHistoryText()}`,
        `Ya desayunó: ${profile?.breakfastDone || hasConsumedMeal("desayuno") ? "sí" : "no"}`,
        `Ya comió: ${profile?.lunchDone || hasConsumedMeal("comida") ? "sí" : "no"}`,
        mealContextText()
      ];
      if (key === "compras" && smartSections.recetas?.texto) {
        recommendations.push(`Última receta generada:\n${smartSections.recetas.texto}`);
      }
      const button = document.querySelector(`[data-ai-section="${key}"]`);
      if (button) button.disabled = true;
      const loadingData = { activa: false, estado: "Consultando...", texto: "Estoy generando una respuesta con tus datos. Puede tardar unos segundos.", dayLabel, timeLabel, loading: true };
      if (key === "dashboard") {
        if ($("planSubtitle")) $("planSubtitle").textContent = loadingData.texto;
      } else {
        smartSections[key] = loadingData;
        if (section === key) {
          renderGeneric(key);
          bindAssistantButtons();
        }
      }
      let data;
      try {
        const requestFn = key === "recetas" ? requestFullRecipePlan : key === "compras" ? requestShoppingPlan : requestAiPlan;
        data = await requestFn({ usuario: resultado.usuario, recomendaciones: recommendations }, ["recetas", "compras"].includes(key) ? RECIPE_TIMEOUT_MS : AI_TIMEOUT_MS);
      } catch (error) {
        data = {
          activa: false,
          estado: "No generado.",
          texto: error.message || "No se pudo generar la respuesta."
        };
      }
      smartSections[key] = { ...data, dayLabel, timeLabel };
      if (key === "recetas") {
        shoppingCheckedCache[localDateId()] = [];
        saveAppState("shoppingChecked", shoppingCheckedCache);
        smartSections.compras = buildShoppingFromText(data.texto, dayLabel, timeLabel);
        if (data.activa && data.texto) {
          await saveGeneratedRecipeEntry({
            date: localDateId(),
            mealKey: "receta",
            mealLabel: "Receta",
            title: recipeTitleFromText(data.texto),
            text: data.texto,
            source: "recetas"
          });
        }
      } else if (key === "compras") {
        const sourceText = data.activa ? data.texto : smartSections.recetas?.texto;
        smartSections.compras = buildShoppingFromText(sourceText, dayLabel, timeLabel, data.estado);
        if (!smartSections.compras.items.length && smartSections.recetas?.texto) {
          smartSections.compras = buildShoppingFromText(smartSections.recetas.texto, dayLabel, timeLabel);
        }
      }
      saveSmartSections();
      if (key === "dashboard") {
        renderMeals();
        showSection("dashboard");
      } else if (section === key) {
        renderGeneric(key);
        bindAssistantButtons();
      }
      if (key === "compras") {
        renderMeals();
      }
      if (section === "ia") {
        $("aiOutput").textContent = `${data.estado}\n\n${data.texto}`;
      }
    }

    function renderChat() {
      if (!chatHistory.length) {
        $("chatBox").innerHTML = '<div class="zero-state">Haz una pregunta. Ejemplos: "buenos días, qué desayuno", "dame una receta", "qué compro", "qué entreno hoy".</div>';
        return;
      }

      $("chatBox").innerHTML = chatHistory.map(item => `<div class="message ${item.role}">${escapeHtml(item.text).replaceAll("\n", "<br>")}</div>`).join("");
      $("chatBox").scrollTop = $("chatBox").scrollHeight;
    }

    function classifyChatIntent(text) {
      const lower = text.toLowerCase();
      if (/(receta|cocinar|preparar|comer|desayuno|comida|cena|snack|merienda)/.test(lower)) return "recetas";
      if (/(compra|comprar|ingrediente|super|mercado|lista)/.test(lower)) return "compras";
      if (/(entreno|entrenar|rutina|correr|calentar|calentamiento|ejercicio)/.test(lower)) return "entreno";
      if (/(plan|menú|menu|nutricional|día|hoy|semana)/.test(lower)) return "plan";
      return "chat";
    }

    async function sendChat() {
      if (sendingChat) return;
      const text = $("chatInput").value.trim();
      if (!text) return;
      sendingChat = true;
      try {
        $("chatInput").value = "";
        chatHistory.push({ role: "user", text });
        chatHistory.push({ role: "assistant", text: "Consultando con tus datos guardados..." });
        renderChat();

        if (!resultado) {
          applyProfileToForm();
          await evaluar(false);
        }

      const intent = classifyChatIntent(text);
      const profile = getProfile();
      const now = new Date();
      const dayLabel = now.toLocaleDateString("es-MX", { weekday: "long" });
      const timeLabel = now.toLocaleTimeString("es-MX", { hour: "2-digit", minute: "2-digit" });
      const activity = activitySummary();
      const dayStatus = todayTrainingStatus(profile);
      const recommendations = [
        ...(resultado?.recomendaciones || []),
        `Pregunta del usuario: ${text}`,
        `Intención detectada: ${intent}`,
        `Día actual: ${dayLabel}`,
        `Hora actual: ${timeLabel}`,
        `Perfil: ${profile?.sport}, objetivo ${profile?.goal}, preferencia ${profile?.preference}`,
        `Días de entrenamiento seleccionados: ${profile?.days || "no definido"}`,
        `Hoy está seleccionado para entrenar: ${dayStatus.isSelected ? "sí" : "no"}`,
        `Actividad de hoy: ${activity.todayKm.toFixed(1)} km`,
        `Kilómetros últimos 7 días: ${activity.weekKm.toFixed(1)} km`,
        `Minutos últimos 7 días: ${activity.weekMinutes} min`,
        `Historial reciente de actividad:\n${activityHistoryText()}`,
        `Ya desayunó: ${profile?.breakfastDone || hasConsumedMeal("desayuno") ? "sí" : "no"}`,
        `Ya comió: ${profile?.lunchDone || hasConsumedMeal("comida") ? "sí" : "no"}`,
        mealContextText(),
        `Contexto guardado: plan=${Boolean(smartSections.plan)}, receta=${Boolean(smartSections.recetas)}, compras=${Boolean(smartSections.compras)}, entreno=${Boolean(smartSections.entreno)}`
      ];
      if (intent === "compras" && smartSections.recetas?.texto) {
        recommendations.push(`Última receta generada:\n${smartSections.recetas.texto}`);
        recommendations.push("Devuelve solo ingredientes para comprar, uno por línea, con cantidad si existe.");
      }

      $("sendChat").disabled = true;
      $("chatInput").disabled = true;
      let data;
      try {
        const requestFn = intent === "recetas" ? requestFullRecipePlan : intent === "compras" ? requestShoppingPlan : requestAiPlan;
        data = await requestFn({ usuario: resultado.usuario, recomendaciones: recommendations }, ["recetas", "compras"].includes(intent) ? RECIPE_TIMEOUT_MS : AI_TIMEOUT_MS);
      } catch (error) {
        data = {
          activa: false,
          estado: "No generado.",
          texto: error.message || "No se pudo generar la respuesta."
        };
      } finally {
        $("sendChat").disabled = false;
        $("chatInput").disabled = false;
        $("chatInput").focus();
      }
      chatHistory[chatHistory.length - 1] = { role: "assistant", text: `${data.estado}\n\n${data.texto}` };
      chatHistory = chatHistory.slice(-30);
      saveAppState("chatHistory", chatHistory);

      if (["recetas", "compras", "entreno", "plan"].includes(intent)) {
        smartSections[intent] = { ...data, dayLabel, timeLabel };
        if (intent === "recetas") {
          shoppingCheckedCache[localDateId()] = [];
          saveAppState("shoppingChecked", shoppingCheckedCache);
          smartSections.compras = buildShoppingFromText(data.texto, dayLabel, timeLabel);
          if (data.activa && data.texto) {
            await saveGeneratedRecipeEntry({
              date: localDateId(),
              mealKey: "chat",
              mealLabel: "Chat",
              title: recipeTitleFromText(data.texto),
              text: data.texto,
              source: "chat"
            });
          }
        } else if (intent === "compras") {
          const sourceText = data.activa ? data.texto : smartSections.recetas?.texto;
          smartSections.compras = buildShoppingFromText(sourceText, dayLabel, timeLabel, data.estado);
          if (!smartSections.compras.items.length && smartSections.recetas?.texto) {
            smartSections.compras = buildShoppingFromText(smartSections.recetas.texto, dayLabel, timeLabel);
          }
        }
        saveSmartSections();
      }

      renderChat();
      } finally {
        sendingChat = false;
      }
    }

    async function login() {
      const response = await fetch("/api/auth/login", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ usuario: $("loginUser").value, clave: $("loginPass").value })
      });
      if (!response.ok) {
        $("setupMessage").textContent = "Usuario o contraseña incorrectos.";
        return;
      }
      const data = await response.json();
      session = { autenticado: true, token: "", nombre: data.nombre, usuario: data.usuario, rol: data.rol, correo: data.correo, telefono: data.telefono };
      sessionExpired = false;
      smartSections = {};
      chatHistory = [];
      adminConsoleHistory = [];
      shoppingCheckedCache = {};
      mealLogs = [];
      exerciseLogs = [];
      generatedWorkoutHistory = [];
      generatedMealHistory = [];
      recipeMealHistory = [];
      recipeHistory = [];
      openedRecipeKey = "";
      loadingRecipeKey = "";
      openedShoppingKey = "";
      loadingShoppingKey = "";
      recipeErrors = {};
      shoppingErrors = {};
      generatedDishSyncKeys = new Set();
      generatedWorkoutSyncKeys = new Set();
      streakData = null;
      await loadProfileFromDatabase();
      await loadAppStateFromDatabase();
      $("setupMessage").textContent = "Sesión iniciada.";
      pintarSesion();
      if (session?.rol === "admin") {
        $("setupModal").classList.remove("open");
        document.body.classList.remove("locked-session");
        showSection("admin");
      } else if (!getProfile()) {
        openSetup("profile");
      } else {
        await evaluar(true);
      }
    }

    async function logout() {
      try {
        await fetch("/api/auth/logout", { method: "POST", headers: authHeaders() });
      } catch {
        // ignore network errors during logout
      }
      session = null;
      profileCache = null;
      sessionExpired = false;
      smartSections = {};
      chatHistory = [];
      adminConsoleHistory = [];
      shoppingCheckedCache = {};
      mealLogs = [];
      exerciseLogs = [];
      generatedWorkoutHistory = [];
      generatedMealHistory = [];
      recipeMealHistory = [];
      recipeHistory = [];
      openedRecipeKey = "";
      loadingRecipeKey = "";
      openedShoppingKey = "";
      loadingShoppingKey = "";
      recipeErrors = {};
      shoppingErrors = {};
      generatedDishSyncKeys = new Set();
      generatedWorkoutSyncKeys = new Set();
      streakData = null;
      $("setupMessage").textContent = "Continuas como invitado.";
      pintarSesion();
      renderEmptyDashboard();
      showSection("dashboard");
    }

    function pintarSesion() {
      const nombre = sessionExpired ? "Invitado" : session?.nombre || "Invitado";
      const rol = sessionExpired ? "guest" : session?.rol || "guest";
      const profile = getProfile();
      activeAvatar = profile?.avatar || activeAvatar || "man";
      document.body.classList.toggle("admin-session", rol === "admin");
      $("welcomeName").textContent = `Hola, ${nombre}`;
      $("welcomeRole").textContent = rol === "admin" ? "Administrador · acceso completo" : rol === "user" ? "Usuario registrado" : "Modo cliente sin cuenta";
      $("avatar").src = activeAvatar === "woman" ? "/assets/profile/default-woman.png" : "/assets/profile/default-man.png";
      if (rol === "admin") {
        if ($("authButton")) $("authButton").style.display = "";
        if ($("authButton")) $("authButton").textContent = "Cerrar sesión";
      } else if (session && !sessionExpired) {
        if ($("authButton")) $("authButton").style.display = getProfile()?.configured ? "none" : "";
        if ($("authButton")) $("authButton").textContent = "Primera config";
      } else {
        if ($("authButton")) $("authButton").style.display = "";
        if ($("authButton")) $("authButton").textContent = "Login / Registro";
      }
      if (section === "perfil") {
        // Re-render perfil panel so its UI (including profile logout) matches session state
        renderGeneric("perfil");
      }
    }

    async function abrirConsola() {
      if (session?.rol !== "admin") {
        $("consoleBox").textContent = "Bloqueado: inicia sesión como administrador / clave-segura.";
        return;
      }
      const response = await fetch("/api/admin/consola", { headers: authHeaders() });
      if (!response.ok) {
        $("consoleBox").textContent = "No autorizado.";
        return;
      }
      const data = await response.json();
      $("aUsuarios").textContent = data.usuariosRegistrados;
      $("aAdmins").textContent = data.admins;
      $("aSesiones").textContent = data.sesionesActivas;
      $("aTokens").textContent = data.tokensEstimados;
      $("aPlatillos").textContent = data.platillosGenerados;
      $("aConsumidos").textContent = data.platillosConsumidos;
      $("aRutinas").textContent = data.rutinasRegistradas;
      $("aIa").textContent = data.aiRequests;
      $("adminUsers").innerHTML = (data.usuarios || []).slice(0, 8).map(user => `
        <div class="admin-user-pill">
          <strong>${escapeHtml(user.usuario)} · ${escapeHtml(user.nombre)}</strong>
          <span>${escapeHtml(user.rol)} · ${escapeHtml(user.correo || "-")} · ${escapeHtml(user.telefono || "-")}</span>
        </div>`).join("");
      $("consoleBox").textContent = data.lineas.map((linea, i) => `${String(i + 1).padStart(2, "0")}  ${linea}`).join("\n");
    }

    async function runAdminCommand() {
      if (session?.rol !== "admin") {
        $("consoleBox").textContent = "Bloqueado: inicia sesión como administrador / clave-segura.";
        return;
      }

      const command = $("adminCommand").value.trim() || "help";
      $("adminCommand").value = "";
      adminConsoleHistory.push(`Admin: ${command}`);
      adminConsoleHistory = adminConsoleHistory.slice(-12);
      const response = await fetch("/api/admin/command", {
        method: "POST",
        headers: authHeaders({ "Content-Type": "application/json" }),
        body: JSON.stringify({ command, history: adminConsoleHistory })
      });

      if (!response.ok) {
        $("consoleBox").textContent = "No autorizado.";
        return;
      }

      const data = await response.json();
      if (data.lineas[0] === "CLEAR") {
        $("consoleBox").textContent = "";
        return;
      }

      const current = $("consoleBox").textContent.trim();
      const next = [`> ${command}`, ...data.lineas].join("\n");
      adminConsoleHistory.push(`Sistema: ${data.lineas.join(" | ")}`);
      adminConsoleHistory = adminConsoleHistory.slice(-12);
      $("consoleBox").textContent = current ? `${current}\n\n${next}` : next;
    }

    async function pedirIa() {
      $("aiOutput").textContent = "Consultando...";
      const user = resultado?.usuario || {
        nombre: session?.nombre || "Invitado",
        objetivo: getProfile()?.goal || "salud",
        nivel: "principiante",
        dieta: "normal",
        lesion: false,
        lugar: "casa",
        minutos: 30,
        equipo: "sin equipo",
        edad: 25
      };
      if (!resultado) resultado = { usuario: user, recomendaciones: ["Configuración inicial pendiente."], reglasActivadas: [], bitacora: [] };
      await askSectionAssistant("dashboard");
      $("aiOutput").textContent = smartSections.dashboard ? `${smartSections.dashboard.estado}\n\n${smartSections.dashboard.texto}` : "Primero configura tu perfil.";
    }

    function limpiar() {
      $("nombre").value = session?.nombre || "Invitado";
      $("objetivo").value = "salud";
      $("nivel").value = "principiante";
      $("dieta").value = "normal";
      $("lugar").value = "casa";
      $("minutos").value = 30;
      $("equipo").value = "sin equipo";
      $("edad").value = 25;
      $("lesion").checked = false;
      evaluar(true);
    }

    function escapeHtml(value) {
      return String(value).replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;").replaceAll("'", "&#039;");
    }

    iniciar();
  </script>
</body>
</html>
""";
}

internal partial class Program;
