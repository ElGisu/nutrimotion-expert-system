namespace SistemaExperto.Core;

public static class CatalogoReglas
{
    public static IReadOnlyList<Regla> Todas { get; } =
    [
        new(
            "R1",
            "fuerza_basica",
            "Rutina básica de fuerza: 3 días por semana con sentadilla, empuje, jalón y abdomen.",
            "Entrenamiento",
            [new("objetivo", "=", "volumen"), new("nivel", "=", "principiante")],
            "recomendacion(X, fuerza_basica) :- objetivo(X, volumen), nivel(X, principiante)."),
        new(
            "R2",
            "cardio_inicial",
            "Cardio inicial controlado: caminata rápida o bicicleta ligera de 20 a 30 minutos.",
            "Entrenamiento",
            [new("objetivo", "=", "bajar peso"), new("nivel", "=", "principiante")],
            "recomendacion(X, cardio_inicial) :- objetivo(X, bajar_peso), nivel(X, principiante)."),
        new(
            "R3",
            "intervalos_resistencia",
            "Intervalos para resistencia: bloques alternados de intensidad media y recuperación activa.",
            "Entrenamiento",
            [new("objetivo", "=", "resistencia"), new("nivel", "=", "intermedio")],
            "recomendacion(X, intervalos_resistencia) :- objetivo(X, resistencia), nivel(X, intermedio)."),
        new(
            "R4",
            "proteina_vegetal",
            "Proteína vegetal para volumen: incluir legumbres, tofu, soya, semillas y cereales completos.",
            "Nutrición",
            [new("dieta", "=", "vegetariana"), new("objetivo", "=", "volumen")],
            "recomendacion(X, proteina_vegetal) :- dieta(X, vegetariana), objetivo(X, volumen)."),
        new(
            "R5",
            "calentamiento_suave",
            "Calentamiento suave por lesión: movilidad articular, activación ligera y evitar cargas máximas.",
            "Prevención",
            [new("lesion", "=", true)],
            "recomendacion(X, calentamiento_suave) :- lesion(X, true)."),
        new(
            "R6",
            "circuito_casa_30",
            "Circuito en casa de 30 minutos: lagartijas, sentadillas, desplantes y plancha por rondas.",
            "Entrenamiento",
            [new("lugar", "=", "casa"), new("minutos", "<=", 30)],
            "recomendacion(X, circuito_casa_30) :- lugar(X, casa), minutos(X, menor_igual_30)."),
        new(
            "R7",
            "hidratacion_entreno_largo",
            "Hidratación para sesión larga: agua antes, durante y después del entrenamiento.",
            "Nutrición",
            [new("minutos", ">=", 45)],
            "recomendacion(X, hidratacion_entreno_largo) :- minutos(X, mayor_igual_45)."),
        new(
            "R8",
            "habitos_salud_general",
            "Plan de salud general: rutina ligera, sueño constante, caminatas y alimentación equilibrada.",
            "Salud",
            [new("objetivo", "=", "salud"), new("nivel", "=", "principiante")],
            "recomendacion(X, habitos_salud_general) :- objetivo(X, salud), nivel(X, principiante)."),
        new(
            "R9",
            "progresion_intermedia",
            "Progresión intermedia: aumentar carga o repeticiones cada semana con registro de avances.",
            "Entrenamiento",
            [new("nivel", "=", "intermedio"), new("equipo", "!=", "sin equipo")],
            "recomendacion(X, progresion_intermedia) :- nivel(X, intermedio), equipo(X, disponible)."),
        new(
            "R10",
            "bajo_impacto",
            "Trabajo de bajo impacto: bicicleta, caminata inclinada o elíptica para cuidar articulaciones.",
            "Prevención",
            [new("edad", ">=", 45), new("objetivo", "=", "bajar peso")],
            "recomendacion(X, bajo_impacto) :- edad(X, mayor_igual_45), objetivo(X, bajar_peso).")
    ];
}
