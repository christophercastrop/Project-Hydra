using CaeManager.Domain.Operaciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Operaciones;

/// <summary>
/// Q25 (DECISION_LOG del 2026-11-25): dentro de un Tenant TCE no hay reparto por Clientes empresariales, Centros, Trabajadores
/// ni Proyectos. Forma técnica (opción B del diseño del módulo Outbound): una Asignación de Operación Inbound de un Operador CAE
/// externo sobre un Tenant TCE es siempre del Tenant entero, así que <see cref="AsignacionOperacion.Externa"/> no la construye
/// con ninguna dimensión de ámbito. La línea Outbound no cambia («Solo Inbound», decisión de Chris del 2026-11-30): su
/// Asignación de Operación externa acotada sigue siendo legítima.
/// </summary>
public class OperacionInboundExternaUniversalTests
{
    private static readonly Guid TenantTce = Guid.NewGuid();
    private static readonly Guid OperadorCaeExterno = Guid.NewGuid();
    private static readonly DateTime Ahora = DateTime.UtcNow;

    public static TheoryData<string> Dimensiones() =>
        ["RelacionCliente", "Centro", "Trabajador", "Proyecto"];

    private static AmbitoAsignacion ConDimension(string dimension) => dimension switch
    {
        "RelacionCliente" => AmbitoAsignacion.DeRelacionCliente(Guid.NewGuid()),
        "Centro" => new AmbitoAsignacion(CentroId: Guid.NewGuid()),
        "Trabajador" => new AmbitoAsignacion(TrabajadorId: Guid.NewGuid()),
        "Proyecto" => new AmbitoAsignacion(ProyectoId: Guid.NewGuid()),
        _ => throw new ArgumentOutOfRangeException(nameof(dimension))
    };

    private static AsignacionOperacion Externa(ServicioCae servicio, AmbitoAsignacion ambito) =>
        AsignacionOperacion.Externa(TenantTce, OperadorCaeExterno, servicio, ambito, Ahora.AddDays(-1), null, Ahora);

    [Theory]
    [MemberData(nameof(Dimensiones))]
    public void Una_operacion_Inbound_externa_con_cualquier_dimension_de_ambito_no_se_construye(string dimension)
    {
        var ambito = ConDimension(dimension);
        ambito.EsUniversal.Should().BeFalse();

        var crear = () => Externa(ServicioCae.Inbound, ambito);

        crear.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("ambito");
    }

    [Fact]
    public void Una_operacion_Inbound_externa_del_Tenant_entero_se_construye()
    {
        var operacion = Externa(ServicioCae.Inbound, AmbitoAsignacion.Universal);

        operacion.Servicio.Should().Be(ServicioCae.Inbound);
        operacion.Ambito.EsUniversal.Should().BeTrue();
        operacion.EsOperacionInterna.Should().BeFalse();
    }

    /// <summary>Q25 vale solo para Inbound (decisión de Chris): en Outbound el ámbito acotado sigue siendo legítimo.</summary>
    [Theory]
    [MemberData(nameof(Dimensiones))]
    public void Una_operacion_Outbound_externa_acotada_se_sigue_construyendo(string dimension)
    {
        var ambito = ConDimension(dimension);

        var operacion = Externa(ServicioCae.Outbound, ambito);

        operacion.Ambito.Should().Be(ambito);
    }
}
