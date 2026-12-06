using CaeManager.Architecture.Tests.Soporte;
using FluentAssertions;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// DECISION_LOG 2026-12-05: <c>EditarEmpresaCommand</c> rechaza cambiar el CIF de la Empresa contratista de un contrato de
/// acceso vinculado y no finalizado, y lo pregunta por el puerto del Núcleo <c>IUsoCifEmpresaContratista</c>, que
/// implementa Inbound. Fija que Empresas sigue sin conocer Inbound: ningún tipo de <c>Application.Empresas</c> referencia
/// un tipo de Inbound, y la implementación es de Inbound y depende del puerto, no al revés. Lo mide en el IL con
/// <see cref="MedicionDeSrc"/>, el mismo instrumento que <see cref="DependenciasEntreModulosTests"/>.
/// </summary>
public class CifEmpresaContratistaPorPuertoTests
{
    private const string Puerto = "Application.Empresas.IUsoCifEmpresaContratista";
    private const string Handler = "Application.Empresas.Commands.EditarEmpresa.EditarEmpresaCommandHandler";
    private const string Implementacion = "Infrastructure.Inbound.Persistence.UsoCifEmpresaContratistaEnBase";

    [Fact]
    public void Application_Empresas_no_referencia_ningun_tipo_de_Inbound()
    {
        var aristas = MedicionDeSrc.Valor.Aristas;

        // Control positivo: el puerto y el handler se miden como Núcleo; si cambiaran de nombre, el test lo diría.
        aristas.OrigenesDe(Modulo.Nucleo).Should().Contain([Puerto, Handler]);
        aristas.De(Modulo.Nucleo, Modulo.Inbound).Keys
            .Where(origen => origen.StartsWith("Application.Empresas.", StringComparison.Ordinal))
            .Should().BeEmpty("Empresas pregunta por el puerto del Núcleo; no conoce a Inbound");
    }

    [Fact]
    public void La_implementacion_del_puerto_es_de_Inbound_y_depende_del_Nucleo()
    {
        var aristas = MedicionDeSrc.Valor.Aristas;

        aristas.OrigenesDe(Modulo.Inbound).Should().Contain(Implementacion);
        aristas.De(Modulo.Inbound, Modulo.Nucleo).Should().ContainKey(Implementacion)
            .WhoseValue.Should().Contain(Puerto);
    }
}
