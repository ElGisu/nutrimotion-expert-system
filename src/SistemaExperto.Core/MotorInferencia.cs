namespace SistemaExperto.Core;

public sealed class MotorInferencia
{
    private readonly IReadOnlyList<Regla> _reglas;

    public MotorInferencia(IReadOnlyList<Regla>? reglas = null)
    {
        _reglas = reglas ?? CatalogoReglas.Todas;
    }

    public ResultadoInferencia Evaluar(PerfilUsuario usuario, int limite = 20)
    {
        var bitacora = new List<string>
        {
            "SIMULACIÓN DE RESOLUCIÓN LÓGICA",
            "Evaluando reglas con cláusulas de Horn simuladas..."
        };

        var hechosDetectados = usuario.ObtenerHechos()
            .Select(hecho => hecho.ComoTexto())
            .ToList();

        bitacora.Add("Hechos detectados:");
        bitacora.AddRange(hechosDetectados.Select(hecho => $"- {hecho}"));

        var reglasCandidatas = _reglas
            .Where(regla => regla.TieneCondiciones && regla.Condiciones.Any())
            .Take(limite);

        var activadas = new List<Regla>();

        foreach (var regla in reglasCandidatas)
        {
            bitacora.Add($"Evaluando {regla.Id}: {regla.CondicionesComoTexto()}");

            var condicionesCumplidas = regla.Condiciones
                .Where(condicion => condicion.SeCumpleCon(usuario))
                .Select(condicion => condicion.ComoTexto())
                .ToList();

            if (regla.Condiciones.All(condicion => condicion.SeCumpleCon(usuario)))
            {
                activadas.Add(regla);
                bitacora.Add($"Regla encontrada: {regla.Id} - {regla.Cabeza}");
                bitacora.Add($"Recomendación generada: {regla.Recomendacion}");
                bitacora.Add($"Cláusula usada: {regla.ClausulaHorn}");
            }
            else if (condicionesCumplidas.Any())
            {
                bitacora.Add($"Coincidencia parcial: {string.Join("; ", condicionesCumplidas)}");
            }
            else
            {
                bitacora.Add("Sin coincidencias para esta regla.");
            }
        }

        var recomendaciones = activadas
            .Select(regla => regla.Recomendacion)
            .ToList();

        if (!recomendaciones.Any())
        {
            recomendaciones.Add("No se activó una regla exacta. Recomendación general: comenzar con actividad moderada y registrar progreso.");
            bitacora.Add("No hubo reglas exactas; se generó una recomendación general.");
        }

        return new ResultadoInferencia(usuario, activadas, recomendaciones, bitacora, hechosDetectados);
    }

    public IEnumerable<Regla> ConsultarReglasPorCategoria(string categoria)
    {
        foreach (var regla in _reglas.Where(regla => regla.Categoria.Equals(categoria, StringComparison.OrdinalIgnoreCase)))
        {
            yield return regla;
        }
    }

    public IEnumerable<Regla> ConsultarReglasPorAtributo(string atributo)
    {
        return _reglas.Where(regla =>
            regla.Condiciones.Any(condicion => condicion.Atributo.Equals(atributo, StringComparison.OrdinalIgnoreCase)));
    }
}
