using CaeManager.Domain.Proyectos;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Proyectos;

public class ProyectoTecnicoTests
{
    private static readonly Guid ProyectoIdValido = Guid.NewGuid();
    private static readonly Guid TrabajadorIdValido = Guid.NewGuid();

    [Fact]
    public void Crea_una_asignacion_de_tecnico_valida()
    {
        var fechaAlta = new DateOnly(2026, 8, 1);

        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, fechaAlta);

        proyectoTecnico.ProyectoId.Should().Be(ProyectoIdValido);
        proyectoTecnico.TrabajadorId.Should().Be(TrabajadorIdValido);
        proyectoTecnico.FechaAlta.Should().Be(fechaAlta);
        proyectoTecnico.FechaBaja.Should().BeNull();
        proyectoTecnico.EstaActivo.Should().BeTrue();
    }

    [Fact]
    public void Rechaza_un_proyecto_vacio()
    {
        var accion = () => new ProyectoTecnico(Guid.Empty, TrabajadorIdValido, new DateOnly(2026, 8, 1));

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Rechaza_un_trabajador_vacio()
    {
        var accion = () => new ProyectoTecnico(ProyectoIdValido, Guid.Empty, new DateOnly(2026, 8, 1));

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DarDeBaja_desactiva_la_asignacion()
    {
        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, new DateOnly(2026, 8, 1));

        proyectoTecnico.DarDeBaja(new DateOnly(2026, 9, 1));

        proyectoTecnico.EstaActivo.Should().BeFalse();
        proyectoTecnico.FechaBaja.Should().Be(new DateOnly(2026, 9, 1));
    }

    [Fact]
    public void DarDeBaja_rechaza_fecha_anterior_al_alta()
    {
        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, new DateOnly(2026, 8, 10));

        var accion = () => proyectoTecnico.DarDeBaja(new DateOnly(2026, 8, 1));

        accion.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ReactivarAlta_vuelve_a_dejar_la_asignacion_activa()
    {
        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, new DateOnly(2026, 8, 1));
        proyectoTecnico.DarDeBaja(new DateOnly(2026, 9, 1));

        proyectoTecnico.ReactivarAlta();

        proyectoTecnico.EstaActivo.Should().BeTrue();
        proyectoTecnico.FechaBaja.Should().BeNull();
        proyectoTecnico.MotivoBaja.Should().BeNull("un participante activo no tiene motivo de baja");
    }

    /// <summary>D-4 (#2005): la baja guarda su motivo; sin indicarlo, es una desasignación a mano.</summary>
    [Theory]
    [InlineData(null, MotivoBajaProyectoTecnico.Desasignado)]
    [InlineData(MotivoBajaProyectoTecnico.FinDelEvento, MotivoBajaProyectoTecnico.FinDelEvento)]
    public void DarDeBaja_guarda_su_motivo(MotivoBajaProyectoTecnico? indicado, MotivoBajaProyectoTecnico esperado)
    {
        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, new DateOnly(2026, 8, 1));

        if (indicado is { } motivo)
            proyectoTecnico.DarDeBaja(new DateOnly(2026, 9, 1), motivo);
        else
            proyectoTecnico.DarDeBaja(new DateOnly(2026, 9, 1));

        proyectoTecnico.MotivoBaja.Should().Be(esperado);
    }

    [Theory]
    [InlineData("2026-09-01", "2026-09-01")]
    [InlineData("2026-07-01", "2026-08-01")]
    public void DarDeBajaPorCierre_usa_la_fecha_de_cierre_o_el_alta_si_entro_despues(string cierre, string esperada)
    {
        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, new DateOnly(2026, 8, 1));

        proyectoTecnico.DarDeBajaPorCierre(DateOnly.Parse(cierre), MotivoBajaProyectoTecnico.CierreDelProyecto);

        proyectoTecnico.FechaBaja.Should().Be(DateOnly.Parse(esperada));
        proyectoTecnico.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.CierreDelProyecto);
    }

    [Theory]
    [InlineData(2026, 12, 20, 1, true)]
    [InlineData(2027, 1, 20, 2, false)]
    [InlineData(2027, 1, 1, 2, false)]
    public void FacturableEnMes_excluye_desde_enero_el_alta_y_la_baja_por_cierre_del_mismo_dia(
        int anyo, int mes, int dia, int primeraBajaQueCuenta, bool esperado)
    {
        var inicio = new DateOnly(anyo, mes, 1);
        var cierre = new DateOnly(anyo, mes, dia);
        var tecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, cierre);
        tecnico.DarDeBajaPorCierre(cierre, MotivoBajaProyectoTecnico.CierreDelProyecto);

        var facturable = ProyectoTecnico.FacturableEnMes(
            inicio, inicio.AddMonths(1).AddDays(-1), new DateOnly(anyo, mes, primeraBajaQueCuenta)).Compile();

        facturable(tecnico).Should().Be(esperado);
    }

    /// <summary>
    /// La baja del cierre lleva el último día que se estuvo y la de una desasignación el primero que ya no: al cambiar de motivo
    /// pasa al día siguiente salvo en los cierres anteriores al 31 de diciembre de 2026 y en las altas sin días facturables.
    /// </summary>
    [Theory]
    [InlineData("2026-11-05", "2026-11-30", "2026-11-30")]
    [InlineData("2026-11-05", "2026-12-30", "2026-12-30")]
    [InlineData("2026-11-05", "2026-12-31", "2027-01-01")]
    [InlineData("2026-12-31", "2026-12-31", "2027-01-01")]
    [InlineData("2026-11-05", "2027-02-01", "2027-02-02")]
    [InlineData("2027-01-31", "2027-02-01", "2027-02-02")]
    [InlineData("2027-02-01", "2027-02-01", "2027-02-01")]
    [InlineData("2027-03-01", "2027-02-20", "2027-03-01")]
    public void DeshacerBajaPorCierre_de_quien_no_puede_volver_pasa_al_primer_dia_que_ya_no_estuvo(string alta, string cierre, string esperada)
    {
        var fechaCierre = DateOnly.Parse(cierre);
        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, DateOnly.Parse(alta));
        proyectoTecnico.DarDeBajaPorCierre(fechaCierre, MotivoBajaProyectoTecnico.CierreDelProyecto);

        proyectoTecnico.DeshacerBajaPorCierre(puedeVolver: false, fechaCierre);

        proyectoTecnico.FechaBaja.Should().Be(DateOnly.Parse(esperada));
        proyectoTecnico.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);
    }

    [Fact]
    public void DarDeBajaPorCierre_no_reescribe_una_baja_anterior()
    {
        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, new DateOnly(2026, 8, 1));
        proyectoTecnico.DarDeBaja(new DateOnly(2026, 8, 10));

        proyectoTecnico.DarDeBajaPorCierre(new DateOnly(2026, 9, 1), MotivoBajaProyectoTecnico.CierreDelProyecto);

        proyectoTecnico.FechaBaja.Should().Be(new DateOnly(2026, 8, 10));
        proyectoTecnico.MotivoBaja.Should().Be(MotivoBajaProyectoTecnico.Desasignado);
    }

    [Fact]
    public void DarDeBaja_rechaza_un_motivo_desconocido()
    {
        var proyectoTecnico = new ProyectoTecnico(ProyectoIdValido, TrabajadorIdValido, new DateOnly(2026, 8, 1));

        var accion = () => proyectoTecnico.DarDeBaja(new DateOnly(2026, 9, 1), (MotivoBajaProyectoTecnico)99);

        accion.Should().Throw<ArgumentOutOfRangeException>();
        proyectoTecnico.EstaActivo.Should().BeTrue();
    }
}
