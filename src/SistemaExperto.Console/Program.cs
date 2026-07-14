using SistemaExperto.Core;

Console.OutputEncoding = System.Text.Encoding.UTF8;

var motor = new MotorInferencia();

if (args.Contains("--demo", StringComparer.OrdinalIgnoreCase))
{
    EjecutarDemo(motor);
    return;
}

MostrarEncabezado();

while (true)
{
    Console.WriteLine();
    Console.WriteLine("MENÚ DE CONSULTAS");
    Console.WriteLine("1. Consultar usuarios de ejemplo");
    Console.WriteLine("2. Mostrar datos de un usuario");
    Console.WriteLine("3. Generar recomendaciones automáticas");
    Console.WriteLine("4. Filtrar usuarios por objetivo con LINQ");
    Console.WriteLine("5. Ver catálogo de reglas y cláusulas de Horn");
    Console.WriteLine("6. Capturar usuario nuevo");
    Console.WriteLine("0. Salir");
    Console.Write("Selecciona una opción: ");

    var opcion = Console.ReadLine();
    Console.WriteLine();

    switch (opcion)
    {
        case "1":
            MostrarUsuarios();
            break;
        case "2":
            MostrarDatosUsuario();
            break;
        case "3":
            GenerarRecomendaciones(motor, ElegirUsuario());
            break;
        case "4":
            FiltrarUsuarios();
            break;
        case "5":
            MostrarReglas();
            break;
        case "6":
            GenerarRecomendaciones(motor, CapturarUsuario());
            break;
        case "0":
            Console.WriteLine("Fin de la consulta.");
            return;
        default:
            Console.WriteLine("Opción no válida.");
            break;
    }
}

static void MostrarEncabezado()
{
    Console.WriteLine("SISTEMA EXPERTO DE RECOMENDACIÓN");
    Console.WriteLine("Motor de inferencia con reglas lógicas, LINQ y cláusulas de Horn simuladas.");
}

static void MostrarUsuarios()
{
    Console.WriteLine("USUARIOS REGISTRADOS");
    foreach (var resumen in UsuariosDemo.NombresConResumen())
    {
        Console.WriteLine($"- {resumen}");
    }
}

static void MostrarDatosUsuario()
{
    var usuario = ElegirUsuario();
    Console.WriteLine($"Usuario: {usuario.Nombre}");
    Console.WriteLine($"Objetivo: {usuario.Objetivo}");
    Console.WriteLine($"Nivel: {usuario.Nivel}");
    Console.WriteLine($"Dieta: {usuario.Dieta}");
    Console.WriteLine($"Lesión: {(usuario.Lesion ? "sí" : "no")}");
    Console.WriteLine($"Lugar: {usuario.Lugar}");
    Console.WriteLine($"Minutos: {usuario.Minutos}");
    Console.WriteLine($"Equipo: {usuario.Equipo}");
    Console.WriteLine($"Edad: {usuario.Edad}");
}

static PerfilUsuario ElegirUsuario()
{
    MostrarUsuarios();
    Console.Write("Nombre del usuario: ");
    var nombre = Console.ReadLine() ?? string.Empty;

    return UsuariosDemo.Todos.FirstOrDefault(usuario =>
        usuario.Nombre.Equals(nombre, StringComparison.OrdinalIgnoreCase)) ?? UsuariosDemo.Todos[0];
}

static void GenerarRecomendaciones(MotorInferencia motor, PerfilUsuario usuario)
{
    var resultado = motor.Evaluar(usuario);

    Console.WriteLine($"Usuario: {resultado.Usuario.Nombre}");
    Console.WriteLine($"Objetivo: {resultado.Usuario.Objetivo}");
    Console.WriteLine($"Nivel: {resultado.Usuario.Nivel}");
    Console.WriteLine("Recomendaciones:");
    foreach (var recomendacion in resultado.Recomendaciones)
    {
        Console.WriteLine($"- {recomendacion}");
    }

    Console.WriteLine();
    foreach (var linea in resultado.Bitacora)
    {
        Console.WriteLine(linea);
    }
}

static void FiltrarUsuarios()
{
    Console.Write("Objetivo a buscar (volumen, bajar peso, resistencia, salud): ");
    var objetivo = Console.ReadLine() ?? string.Empty;
    var usuarios = UsuariosDemo.FiltrarPorObjetivo(objetivo).ToList();

    Console.WriteLine("Resultado de consulta LINQ Where + Select:");
    foreach (var usuario in usuarios.Select(usuario => $"{usuario.Nombre} - {usuario.Nivel} - {usuario.Lugar}"))
    {
        Console.WriteLine($"- {usuario}");
    }

    if (!usuarios.Any())
    {
        Console.WriteLine("- No se encontraron usuarios con ese objetivo.");
    }
}

static void MostrarReglas()
{
    foreach (var regla in CatalogoReglas.Todas)
    {
        Console.WriteLine($"{regla.Id} | {regla.Cabeza}");
        Console.WriteLine($"Condiciones: {regla.CondicionesComoTexto()}");
        Console.WriteLine($"Cláusula: {regla.ClausulaHorn}");
        Console.WriteLine();
    }
}

static PerfilUsuario CapturarUsuario()
{
    Console.Write("Nombre: ");
    var nombre = Leer("Invitado");
    Console.Write("Objetivo: ");
    var objetivo = Leer("salud");
    Console.Write("Nivel: ");
    var nivel = Leer("principiante");
    Console.Write("Dieta: ");
    var dieta = Leer("normal");
    Console.Write("¿Tiene lesión? (s/n): ");
    var lesion = Leer("n").StartsWith("s", StringComparison.OrdinalIgnoreCase);
    Console.Write("Lugar: ");
    var lugar = Leer("casa");
    Console.Write("Minutos disponibles: ");
    var minutos = int.TryParse(Console.ReadLine(), out var valorMinutos) ? valorMinutos : 30;
    Console.Write("Equipo: ");
    var equipo = Leer("sin equipo");
    Console.Write("Edad: ");
    var edad = int.TryParse(Console.ReadLine(), out var valorEdad) ? valorEdad : 20;

    return new PerfilUsuario(nombre, objetivo, nivel, dieta, lesion, lugar, minutos, equipo, edad);
}

static string Leer(string valorPorDefecto)
{
    var texto = Console.ReadLine();
    return string.IsNullOrWhiteSpace(texto) ? valorPorDefecto : texto.Trim();
}

static void EjecutarDemo(MotorInferencia motor)
{
    MostrarEncabezado();
    Console.WriteLine();
    MostrarUsuarios();
    Console.WriteLine();
    GenerarRecomendaciones(motor, UsuariosDemo.Todos[0]);
    Console.WriteLine();
    Console.WriteLine("Consulta perezosa con yield return: reglas de categoría Entrenamiento");
    foreach (var regla in motor.ConsultarReglasPorCategoria("Entrenamiento").Take(3))
    {
        Console.WriteLine($"- {regla.Id}: {regla.Cabeza}");
    }
}
