namespace SistemaExperto.Core;

public static class UsuariosDemo
{
    public static IReadOnlyList<PerfilUsuario> Todos { get; } =
    [
        new("Juan", "volumen", "principiante", "vegetariana", true, "casa", 30, "mancuernas", 20),
        new("Ana", "bajar peso", "principiante", "normal", false, "gimnasio", 45, "maquinas", 48),
        new("Luis", "resistencia", "intermedio", "normal", false, "parque", 50, "sin equipo", 22),
        new("Marta", "salud", "principiante", "normal", true, "casa", 25, "sin equipo", 51),
        new("Diego", "volumen", "intermedio", "normal", false, "gimnasio", 60, "barra", 24)
    ];

    public static IEnumerable<PerfilUsuario> FiltrarPorObjetivo(string objetivo)
    {
        return Todos.Where(usuario => usuario.Objetivo.Equals(objetivo, StringComparison.OrdinalIgnoreCase));
    }

    public static IEnumerable<string> NombresConResumen()
    {
        return Todos.Select(usuario => $"{usuario.Nombre} | objetivo: {usuario.Objetivo} | nivel: {usuario.Nivel}");
    }
}
