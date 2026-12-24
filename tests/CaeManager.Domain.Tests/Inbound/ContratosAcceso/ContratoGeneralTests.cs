using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ContratosAcceso;

/// <summary>Contrato general del Centro (Chris, 2026-12-23): una fila por Empresa contratista, con los mismos términos.</summary>
public class ContratoGeneralTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);
    private static readonly DateOnly Fin = new(2026, 12, 31);
    private static readonly DateTime Ahora = new(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc);
    private static readonly CondicionesContratoAcceso ConLimites = new(
        TipoContratoAcceso.Recurrente, null, null, 10, null, "Aforo de la nave", cupoTrabajadoresSubcontratista: 4);

    private static ContratoAcceso General(string? nombre = "Mantenimiento anual") => ContratoAcceso.Crear(
        Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, Fin, "Notas de la primera", ConLimites, nombre: nombre, general: true);

    [Fact]
    public void La_segunda_Empresa_contratista_recibe_los_terminos_del_general_en_su_propia_fila()
    {
        var general = General();
        var empresa = Guid.NewGuid();

        var segunda = ContratoAcceso.CrearEnGeneral(general, empresa, notas: null, pendienteDeConfirmar: true);

        general.ContratoGeneralId.Should().Be(general.Id);
        general.EsGeneral.Should().BeTrue();
        segunda.ContratoGeneralId.Should().Be(general.Id);
        segunda.EsGeneral.Should().BeTrue();
        segunda.Should().BeEquivalentTo(new
        {
            general.ClienteEmpresarialId,
            general.CentroId,
            EmpresaContratistaId = empresa,
            general.FechaInicio,
            general.FechaFin,
            general.Nombre,
            general.Condiciones,
            Notas = (string?)null,
            Estado = EstadoContratoAcceso.PendienteDeConfirmar,
        });
    }

    [Fact]
    public void No_se_asigna_dos_veces_la_misma_ni_a_un_contrato_propio_ni_a_uno_cerrado()
    {
        var general = General();
        var propio = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, Fin, null);
        var cerrado = General();
        cerrado.Finalizar(Inicio.AddDays(5));

        FluentActions.Invoking(() => ContratoAcceso.CrearEnGeneral(general, general.EmpresaContratistaId, null)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => ContratoAcceso.CrearEnGeneral(propio, Guid.NewGuid(), null)).Should().Throw<InvalidOperationException>();
        FluentActions.Invoking(() => ContratoAcceso.CrearEnGeneral(cerrado, Guid.NewGuid(), null)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Editar_una_fila_iguala_las_demas_sin_cambiar_su_estado()
    {
        var general = General();
        var segunda = ContratoAcceso.CrearEnGeneral(general, Guid.NewGuid(), null);
        segunda.Suspender();
        general.Renombrar("  Parada de agosto ").Should().BeTrue();

        segunda.AdoptarTerminosDelGeneral(general, OrigenCambioVigencia.Edicion, Guid.NewGuid(), Ahora).Should().BeTrue();

        segunda.Nombre.Should().Be("Parada de agosto");
        segunda.Estado.Should().Be(EstadoContratoAcceso.Suspendido);
        segunda.AdoptarTerminosDelGeneral(general, OrigenCambioVigencia.Edicion, Guid.NewGuid(), Ahora).Should().BeFalse("ya coincide");
        FluentActions.Invoking(() => segunda.AdoptarTerminosDelGeneral(General(), OrigenCambioVigencia.Edicion, Guid.NewGuid(), Ahora))
            .Should().Throw<InvalidOperationException>("es otro contrato general");
    }

    [Theory]
    [InlineData(OrigenCambioVigencia.Renovacion, RegistroAuditoria.AccionRenovado)]
    [InlineData(OrigenCambioVigencia.Edicion, null)]
    public void Renovar_el_general_se_registra_como_renovacion_en_cada_fila(OrigenCambioVigencia origen, string? accion)
    {
        var general = General();
        var segunda = ContratoAcceso.CrearEnGeneral(general, Guid.NewGuid(), null);
        ((IAccionAuditoriaPropia)segunda).ConsumirAccionAuditoria();
        general.Renovar(Fin.AddMonths(6), Guid.NewGuid(), Ahora);

        segunda.AdoptarTerminosDelGeneral(general, origen, Guid.NewGuid(), Ahora).Should().BeTrue();

        segunda.FechaFin.Should().Be(Fin.AddMonths(6));
        ((IAccionAuditoriaPropia)segunda).ConsumirAccionAuditoria().Should().Be(accion);
    }

    [Fact]
    public void El_nombre_se_recorta_tiene_tope_y_en_blanco_se_quita()
    {
        var contrato = General();

        contrato.Renombrar("Mantenimiento anual").Should().BeFalse("es el que ya tiene");
        contrato.Renombrar("   ").Should().BeTrue();
        contrato.Nombre.Should().BeNull();
        FluentActions.Invoking(() => contrato.Renombrar(new string('a', ContratoAcceso.LongitudMaximaNombre + 1))).Should().Throw<ArgumentException>();
    }
}
