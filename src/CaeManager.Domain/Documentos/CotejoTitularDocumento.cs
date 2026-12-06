using CaeManager.Domain.Trabajadores.CotejoTitular;

namespace CaeManager.Domain.Documentos;

/// <summary>Resultado de cotejar el nombre leído en un Documento de Trabajador con el Trabajador al que se subió.</summary>
public enum ResultadoCotejoNombreTitular
{
    Coincide,
    NoCoincide,
    SinNombreLeido,
}

/// <summary>
/// Alerta de titular de la Revisión IA (decisión de Chris, 2026-12-06): el nombre que leyó la IA frente al nombre oficial
/// (Nombre y Apellidos) y el alias del Trabajador, sin IA. Es una alerta, no una verificación de identidad: que coincida
/// no prueba que el documento sea de esa persona (la identidad la fija el DNI); que no coincida, o que no se lea ningún
/// nombre, saca la lectura de «Confirmar todos».
///
/// <b>Normalización:</b> la común de Trabajadores, <see cref="NormalizadorNombrePersona"/> (mayúsculas, tildes,
/// diéresis alemanas con y sin transliterar, ß, partículas, guiones, comas y apóstrofos). <b>Regla:</b> se compara palabra
/// a palabra y sin importar el orden; coincide si las palabras leídas y las del nombre oficial (o las del alias) casan
/// una a una, sin ninguna de más ni de menos. Un nombre leído vacío, con dígitos o con iniciales no prueba nada:
/// «sin nombre leído». Un nombre oficial o un alias que no se pueden normalizar (anonimizado, iniciales) no casan con
/// nada. En la duda, alerta: el coste de un falso positivo es que la lectura se acepte de una en una.
///
/// No usa la fecha de nacimiento: la decisión del 2026-12-06 coteja el nombre y el alias. El cotejo con fecha de
/// nacimiento (<see cref="CotejoTitularTrabajador"/>) es otra regla y no se aplica aquí.
/// </summary>
public static class CotejoTitularDocumento
{
    public static ResultadoCotejoNombreTitular Cotejar(string? nombreLeido, string nombreOficial, string? alias)
    {
        var leido = NormalizadorNombrePersona.Normalizar(nombreLeido);
        if (!leido.EsCotejable)
            return ResultadoCotejoNombreTitular.SinNombreLeido;

        return Casan(leido, NormalizadorNombrePersona.Normalizar(nombreOficial))
            || (alias is not null && Casan(leido, NormalizadorNombrePersona.Normalizar(alias)))
            ? ResultadoCotejoNombreTitular.Coincide
            : ResultadoCotejoNombreTitular.NoCoincide;
    }

    private static bool Casan(NombrePersonaNormalizado leido, NombrePersonaNormalizado esperado)
    {
        if (!esperado.EsCotejable || leido.Palabras.Count != esperado.Palabras.Count)
            return false;

        var disponibles = esperado.Palabras.ToList();
        foreach (var palabra in leido.Palabras)
        {
            var indice = disponibles.FindIndex(palabra.Casa);
            if (indice < 0)
                return false;
            disponibles.RemoveAt(indice);
        }

        return true;
    }
}
