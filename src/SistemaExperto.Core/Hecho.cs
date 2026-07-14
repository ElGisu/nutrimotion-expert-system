using System.Globalization;

namespace SistemaExperto.Core;

public sealed record Hecho(string Atributo, string Operador, object Valor)
{
    public bool SeCumpleCon(PerfilUsuario usuario)
    {
        var valorUsuario = ObtenerValor(usuario);

        return Operador switch
        {
            "=" => CompararIgual(valorUsuario, Valor),
            "!=" => !CompararIgual(valorUsuario, Valor),
            "<=" => ConvertirNumero(valorUsuario) <= ConvertirNumero(Valor),
            ">=" => ConvertirNumero(valorUsuario) >= ConvertirNumero(Valor),
            "<" => ConvertirNumero(valorUsuario) < ConvertirNumero(Valor),
            ">" => ConvertirNumero(valorUsuario) > ConvertirNumero(Valor),
            _ => false
        };
    }

    public string ComoTexto()
    {
        var valor = Valor is bool b ? b.ToString().ToLowerInvariant() : Valor.ToString();
        return $"{Atributo} {Operador} {valor}";
    }

    private object ObtenerValor(PerfilUsuario usuario)
    {
        return Atributo.ToLowerInvariant() switch
        {
            "nombre" => usuario.Nombre,
            "objetivo" => usuario.Objetivo,
            "nivel" => usuario.Nivel,
            "dieta" => usuario.Dieta,
            "lesion" => usuario.Lesion,
            "lugar" => usuario.Lugar,
            "minutos" => usuario.Minutos,
            "equipo" => usuario.Equipo,
            "edad" => usuario.Edad,
            _ => string.Empty
        };
    }

    private static bool CompararIgual(object actual, object esperado)
    {
        if (actual is bool actualBool && esperado is bool esperadoBool)
        {
            return actualBool == esperadoBool;
        }

        return string.Equals(
            Convert.ToString(actual, CultureInfo.InvariantCulture),
            Convert.ToString(esperado, CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    private static decimal ConvertirNumero(object valor)
    {
        return Convert.ToDecimal(valor, CultureInfo.InvariantCulture);
    }
}
