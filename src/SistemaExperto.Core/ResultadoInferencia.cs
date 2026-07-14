namespace SistemaExperto.Core;

public sealed record ResultadoInferencia(
    PerfilUsuario Usuario,
    IReadOnlyList<Regla> ReglasActivadas,
    IReadOnlyList<string> Recomendaciones,
    IReadOnlyList<string> Bitacora,
    IReadOnlyList<string> HechosDetectados);
