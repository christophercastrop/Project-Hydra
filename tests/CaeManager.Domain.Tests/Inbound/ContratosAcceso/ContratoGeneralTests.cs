using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ContratosAcceso;

/// <summary>Contrato general del Centro (Chris, 2026-12-23): una fila por Empresa contratista, con los mismos términos.</summary>
public class ContratoGeneralTests
{
    [Fact]
    public void La_fila_acotada_limita_el_acceso_pero_no_las_siguientes_altas_ni_la_renovacion()
    {
        var general = General();
        var periodo = new PeriodoEnGeneral(Inicio.AddDays(1), Fin.AddDays(-1));
        var corta = ContratoAcceso.CrearEnGeneral(general, Guid.NewGuid(), null, periodo: periodo);
        corta.Participaciones.Single().FechaAlta.Should().Be(periodo.Inicio);
        foreach (var dia in new[] { Inicio, periodo.Inicio, periodo.Fin, Fin })
        {
            var dentro = dia == periodo.Inicio || dia == periodo.Fin;
            corta.VigenteEn(dia).Should().Be(dentro);
            ContratoAcceso.EstaVigenteEn(dia).Compile()(corta).Should().Be(dentro);
        }
        var autor = Guid.NewGuid();
        corta.Renovar(Fin.AddMonths(1), autor, Ahora);
        var cambio = corta.HistorialVigencia.Should().ContainSingle().Which;
        cambio.FechaFinAnterior.Should().Be(Fin);
        cambio.FechaFinNueva.Should().Be(Fin.AddMonths(1));
        cambio.RegistradoPorUsuarioId.Should().Be(autor);
        corta.FechaFin.Should().Be(periodo.Fin);
        var tercera = ContratoAcceso.CrearEnGeneral(corta, Guid.NewGuid(), null);
        tercera.FechaInicio.Should().Be(Inicio);
        tercera.FechaFin.Should().Be(Fin.AddMonths(1));
    }

    [Fact]
    public void La_primera_Participacion_en_un_general_indefinido_admite_un_solo_dia_y_no_hereda_el_nuevo_fin()
    {
        var periodo = new PeriodoEnGeneral(Fin, Fin);
        var primera = ContratoAcceso.Crear(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Inicio, null, null,
            general: true, periodo: periodo);
        primera.FinComun.Should().BeNull();
        primera.VigenteEn(Fin).Should().BeTrue();
        primera.VigenteEn(Fin.AddDays(1)).Should().BeFalse();
        primera.Actualizar(Fin.AddDays(3), CambioNotasContrato.Fijar("Primera"), Guid.NewGuid(), Ahora);
        primera.FechaFin.Should().Be(Fin);
        primera.FinComun.Should().Be(Fin.AddDays(3));
        primera.HistorialVigencia.Should().ContainSingle().Which.FechaFinAnterior.Should().BeNull();
        var segunda = ContratoAcceso.CrearEnGeneral(primera, Guid.NewGuid(), null);
        segunda.FechaInicio.Should().Be(Inicio);
        segunda.FechaFin.Should().Be(Fin.AddDays(3));
        segunda.Notas.Should().BeNull();
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 1)]
    [InlineData(5, -305)]
    public void No_cabe_un_periodo_invertido_o_fuera_del_general(int inicio, int fin)
    {
        var periodo = new PeriodoEnGeneral(Inicio.AddDays(inicio), Fin.AddDays(fin));
        FluentActions.Invoking(() => ContratoAcceso.CrearEnGeneral(General(), Guid.NewGuid(), null, periodo: periodo))
            .Should().Throw<ArgumentException>();
    }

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
