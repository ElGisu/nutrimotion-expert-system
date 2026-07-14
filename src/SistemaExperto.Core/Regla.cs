namespace SistemaExperto.Core;

public sealed record Regla(
    string Id,
    string Cabeza,
    string Recomendacion,
    string Categoria,
    IReadOnlyList<Hecho> Condiciones,
    string ClausulaHorn)
{
    public bool TieneCondiciones => Condiciones.Any();

    public bool SeActivaCon(PerfilUsuario usuario)
    {
        return TieneCondiciones && Condiciones.All(condicion => condicion.SeCumpleCon(usuario));
    }

    public string CondicionesComoTexto()
    {
        return string.Join(", ", Condiciones.Select(condicion => condicion.ComoTexto()));
    }
}
