using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// <b>Las claves públicas vigentes del carné solo las pide la rotación.</b> Un carné vale hasta un año (DECISION_LOG
/// 2026-12-24, punto 1) porque la portería recalcula el veredicto en el servidor en cada lectura. Quien verificase la firma por
/// su cuenta con <c>ClavesPublicasVigentes()</c>, como un lector sin conexión, se quedaría solo con la fecha del código: la
/// misma decisión le exige una regla propia y estricta. Un consumidor nuevo se decide, no se añade a esta lista sin más.
/// </summary>
public class ConsumidoresDeLasClavesPublicasVigentesTests
{
    private const string Metodo = "ClavesPublicasVigentes";

    private static readonly string[] Permitidos =
    [
        "src/CaeManager.Application/Inbound/CredencialesAcceso/Commands/RotarClaveFirmaCredenciales/RotarClaveFirmaCredencialesCommand.cs",
        // El contrato y su única implementación.
        "src/CaeManager.Application/Inbound/CredencialesAcceso/IFirmanteCredencialAcceso.cs",
        "src/CaeManager.Infrastructure/Inbound/FirmanteCredencialAcceso.cs",
    ];

    [Fact]
    public void Solo_la_rotacion_pide_las_claves_publicas_vigentes()
    {
        // Por texto y no por tipos: así también cuenta un componente Razor, un cuerpo de método o una llamada por nombre.
        FuentesDeSrc.Archivos()
            .Where(archivo => File.ReadAllText(archivo).Contains(Metodo, StringComparison.Ordinal))
            .Select(FuentesDeSrc.Relativa)
            .Should().BeEquivalentTo(Permitidos,
                "un verificador sin servidor daría por bueno un carné revocado hasta su fecha, que puede quedar a un año");
    }
}
