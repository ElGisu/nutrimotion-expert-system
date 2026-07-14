namespace SistemaExperto.Core;

public sealed record PerfilUsuario(
    string Nombre,
    string Objetivo,
    string Nivel,
    string Dieta,
    bool Lesion,
    string Lugar,
    int Minutos,
    string Equipo,
    int Edad)
{
    public IReadOnlyList<Hecho> ObtenerHechos()
    {
        return
        [
            new("nombre", "=", Nombre),
            new("objetivo", "=", Objetivo),
            new("nivel", "=", Nivel),
            new("dieta", "=", Dieta),
            new("lesion", "=", Lesion),
            new("lugar", "=", Lugar),
            new("minutos", "=", Minutos),
            new("equipo", "=", Equipo),
            new("edad", "=", Edad)
        ];
    }
}
