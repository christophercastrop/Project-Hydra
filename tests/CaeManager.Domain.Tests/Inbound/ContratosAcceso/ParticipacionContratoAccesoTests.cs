using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.ContratosAcceso;

/// <summary>IN-44: un contrato de acceso con varias Empresas contratistas, una participación por cada una.</summary>
public class ParticipacionContratoAccesoTests
{
    private static readonly DateOnly Inicio = new(2026, 3, 1);
    private static readonly DateOnly Fin = new(2026, 3, 31);
    private static readonly Guid Cliente = Guid.NewGuid();
    private static readonly Guid Usuario = Guid.NewGuid();
    private static readonly DateTime Ahora = new(2026, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    private static ContratoAcceso Contrato(Guid contratista, DateOnly? fin = null) =>
        ContratoAcceso.Crear(Cliente, Guid.NewGuid(), contratista, Inicio, fin ?? Fin, null);

    [Fact]
    public void El_alta_crea_la_primera_participacion_activa_con_la_Empresa_del_alta_desde_el_inicio()
    {
        var contratista = Guid.NewGuid();

        var contrato = Contrato(contratista);

        var participacion = contrato.Participaciones.Should().ContainSingle().Subject;
        participacion.ContratoAccesoId.Should().Be(contrato.Id);
        participacion.ClienteEmpresarialId.Should().Be(Cliente);
        participacion.EmpresaContratistaId.Should().Be(contratista).And.Be(contrato.EmpresaContratistaId);
        participacion.Estado.Should().Be(EstadoParticipacionContrato.Activa);
        participacion.EstaActiva.Should().BeTrue();
        participacion.FechaAlta.Should().Be(Inicio);
        participacion.FechaRetirada.Should().BeNull();
        participacion.RetiradaPorUsuarioId.Should().BeNull();
        participacion.RetiradaEnUtc.Should().BeNull();
    }

    [Fact]
    public void Anadir_mete_otra_Empresa_contratista_sin_tocar_la_primera_ni_la_columna_de_compatibilidad()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var contrato = Contrato(primera);

        var nueva = contrato.AnadirParticipacion(segunda, Inicio.AddDays(5));

        contrato.Participaciones.Select(p => p.EmpresaContratistaId).Should().Equal(primera, segunda);
        nueva.ContratoAccesoId.Should().Be(contrato.Id);
        nueva.ClienteEmpresarialId.Should().Be(Cliente);
        nueva.FechaAlta.Should().Be(Inicio.AddDays(5));
        nueva.EstaActiva.Should().BeTrue();
        contrato.EmpresaContratistaId.Should().Be(primera, "la columna de compatibilidad sigue siendo la del alta");
    }

    [Fact]
    public void Anadir_rechaza_al_Cliente_empresarial_y_una_Empresa_vacia()
    {
        var contrato = Contrato(Guid.NewGuid());

        FluentActions.Invoking(() => contrato.AnadirParticipacion(Cliente, Inicio))
            .Should().Throw<ArgumentException>().WithMessage("*propio Cliente empresarial*");
        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.Empty, Inicio))
            .Should().Throw<ArgumentException>().WithMessage("*debe tener una Empresa contratista*");
        contrato.Participaciones.Should().ContainSingle();
    }

    [Fact]
    public void Anadir_rechaza_una_Empresa_que_ya_participa_y_admite_que_vuelva_una_retirada()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(segunda, Inicio);

        FluentActions.Invoking(() => contrato.AnadirParticipacion(segunda, Inicio.AddDays(1)))
            .Should().Throw<InvalidOperationException>().WithMessage("*ya participa*");
        FluentActions.Invoking(() => contrato.AnadirParticipacion(primera, Inicio.AddDays(1)))
            .Should().Throw<InvalidOperationException>("la primera participación cuenta igual que las añadidas");

        contrato.RetirarParticipacion(segunda, Inicio.AddDays(2), Usuario, Ahora);
        var vuelta = contrato.AnadirParticipacion(segunda, Inicio.AddDays(3));

        vuelta.EstaActiva.Should().BeTrue();
        contrato.Participaciones.Where(p => p.EmpresaContratistaId == segunda).Select(p => p.Estado)
            .Should().Equal(EstadoParticipacionContrato.Retirada, EstadoParticipacionContrato.Activa);
    }

    [Fact]
    public void Anadir_exige_un_alta_dentro_del_periodo_contratado_y_los_bordes_cuentan()
    {
        var contrato = Contrato(Guid.NewGuid());

        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddDays(-1)))
            .Should().Throw<ArgumentException>().WithMessage("*antes de su inicio*");
        FluentActions.Invoking(() => contrato.AnadirParticipacion(Guid.NewGuid(), Fin.AddDays(1)))
            .Should().Throw<ArgumentException>().WithMessage("*después de su fin*");

        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio).FechaAlta.Should().Be(Inicio);
        contrato.AnadirParticipacion(Guid.NewGuid(), Fin).FechaAlta.Should().Be(Fin);
    }

    [Fact]
    public void Anadir_en_un_contrato_indefinido_no_tiene_tope_de_fin()
    {
        var contrato = ContratoAcceso.Crear(Cliente, Guid.NewGuid(), Guid.NewGuid(), Inicio, null, null);

        contrato.AnadirParticipacion(Guid.NewGuid(), Inicio.AddYears(3)).EstaActiva.Should().BeTrue();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, true)]
    [InlineData(EstadoContratoAcceso.Activo, true)]
    [InlineData(EstadoContratoAcceso.Suspendido, true)]
    [InlineData(EstadoContratoAcceso.Finalizado, false)]
    [InlineData(EstadoContratoAcceso.Cancelado, false)]
    [InlineData(EstadoContratoAcceso.Rechazado, false)]
    public void Anadir_y_retirar_solo_en_un_contrato_abierto(EstadoContratoAcceso estado, bool admite)
    {
        var primera = Guid.NewGuid();
        var contrato = EnEstado(estado, primera, out var segunda);

        var anadir = () => contrato.AnadirParticipacion(Guid.NewGuid(), Inicio);
        var retirar = () => contrato.RetirarParticipacion(segunda, Inicio.AddDays(1), Usuario, Ahora);

        if (admite)
        {
            anadir.Should().NotThrow();
            retirar.Should().NotThrow();
        }
        else
        {
            anadir.Should().Throw<InvalidOperationException>().WithMessage($"*{estado}*");
            retirar.Should().Throw<InvalidOperationException>().WithMessage($"*{estado}*");
        }
    }

    [Fact]
    public void Retirar_deja_la_participacion_retirada_con_quien_y_cuando()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(segunda, Inicio.AddDays(2));

        contrato.RetirarParticipacion(segunda, Inicio.AddDays(2), Usuario, Ahora);

        var retirada = contrato.Participaciones.Single(p => p.EmpresaContratistaId == segunda);
        retirada.Estado.Should().Be(EstadoParticipacionContrato.Retirada);
        retirada.EstaActiva.Should().BeFalse();
        retirada.FechaRetirada.Should().Be(Inicio.AddDays(2), "el día de alta vale como retirada");
        retirada.RetiradaPorUsuarioId.Should().Be(Usuario);
        retirada.RetiradaEnUtc.Should().Be(Ahora);
        contrato.Participaciones.Single(p => p.EmpresaContratistaId == primera).EstaActiva.Should().BeTrue();
    }

    [Fact]
    public void Retirar_la_ultima_participacion_activa_falla_y_no_la_toca()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var contrato = Contrato(primera);

        FluentActions.Invoking(() => contrato.RetirarParticipacion(primera, Inicio, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");
        contrato.Participaciones.Single().EstaActiva.Should().BeTrue();

        // Con una segunda, se retira la primera; y entonces la segunda pasa a ser la última.
        contrato.AnadirParticipacion(segunda, Inicio);
        contrato.RetirarParticipacion(primera, Inicio, Usuario, Ahora);
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");
    }

    [Fact]
    public void Retirar_rechaza_una_Empresa_que_no_participa_una_ya_retirada_y_datos_invalidos()
    {
        var primera = Guid.NewGuid();
        var segunda = Guid.NewGuid();
        var tercera = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(segunda, Inicio.AddDays(5));
        contrato.AnadirParticipacion(tercera, Inicio);

        FluentActions.Invoking(() => contrato.RetirarParticipacion(Guid.NewGuid(), Inicio.AddDays(6), Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*no participa*");
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(4), Usuario, Ahora))
            .Should().Throw<ArgumentException>().WithMessage("*anterior a la de alta*");
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(6), Guid.Empty, Ahora))
            .Should().Throw<ArgumentException>().WithMessage("*quién*");
        contrato.Participaciones.Single(p => p.EmpresaContratistaId == segunda).EstaActiva.Should().BeTrue();

        contrato.RetirarParticipacion(segunda, Inicio.AddDays(6), Usuario, Ahora);
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Inicio.AddDays(7), Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*no participa*", "una retirada ya no es activa");
    }

    [Fact]
    public void Volver_exige_un_alta_posterior_a_la_ultima_retirada_de_esa_Empresa()
    {
        var segunda = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        contrato.AnadirParticipacion(segunda, Inicio);
        contrato.RetirarParticipacion(segunda, Inicio.AddDays(4), Usuario, Ahora);

        FluentActions.Invoking(() => contrato.AnadirParticipacion(segunda, Inicio.AddDays(4)))
            .Should().Throw<ArgumentException>().WithMessage("*día siguiente a su última retirada*", "el día de la retirada aún es suyo");
        FluentActions.Invoking(() => contrato.AnadirParticipacion(segunda, Inicio.AddDays(1)))
            .Should().Throw<ArgumentException>("tampoco dentro del periodo que ya cubrió");

        contrato.AnadirParticipacion(segunda, Inicio.AddDays(5)).EstaActiva.Should().BeTrue();
    }

    [Fact]
    public void Retirar_no_se_programa_ni_pasa_del_fin_contratado()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var segunda = Guid.NewGuid();
        var futura = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        contrato.AnadirParticipacion(segunda, Inicio);
        contrato.AnadirParticipacion(futura, hoy.AddDays(5));

        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, hoy.AddDays(1), Usuario, Ahora))
            .Should().Throw<ArgumentException>().WithMessage("*posterior a hoy*");
        var trasElFin = new DateTime(2026, 4, 10, 9, 0, 0, DateTimeKind.Utc);
        FluentActions.Invoking(() => contrato.RetirarParticipacion(segunda, Fin.AddDays(1), Usuario, trasElFin))
            .Should().Throw<ArgumentException>().WithMessage("*fin contratado*", "un contrato vencido sin finalizar sigue abierto");
        FluentActions.Invoking(() => contrato.RetirarParticipacion(futura, hoy, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*se anula, no se retira*");

        contrato.RetirarParticipacion(segunda, hoy, Usuario, Ahora);
        contrato.Participaciones.Count(p => p.EstaActiva).Should().Be(2);
    }

    [Fact]
    public void Anular_la_que_aun_no_ha_empezado_no_cuenta_dias_y_no_bloquea_la_vuelta()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var futura = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        contrato.AnadirParticipacion(futura, hoy.AddDays(5));

        contrato.AnularParticipacion(futura, Usuario, Ahora);

        var anulada = contrato.Participaciones.Single(p => p.EmpresaContratistaId == futura);
        anulada.Estado.Should().Be(EstadoParticipacionContrato.Anulada);
        anulada.EstaActiva.Should().BeFalse();
        anulada.FechaRetirada.Should().BeNull("no llegó a estar ningún día en el contrato");
        anulada.RetiradaPorUsuarioId.Should().Be(Usuario);
        anulada.RetiradaEnUtc.Should().Be(Ahora);

        // Vuelve con una participación nueva, también antes de la fecha de alta anulada.
        contrato.AnadirParticipacion(futura, hoy.AddDays(1)).EstaActiva.Should().BeTrue();
        contrato.Participaciones.Where(p => p.EmpresaContratistaId == futura).Select(p => p.Estado)
            .Should().Equal(EstadoParticipacionContrato.Anulada, EstadoParticipacionContrato.Activa);
    }

    [Fact]
    public void Anular_exige_que_no_haya_empezado_que_no_sea_la_ultima_activa_y_un_contrato_abierto()
    {
        var hoy = DiaDeNegocio.De(Ahora);
        var primera = Guid.NewGuid();
        var deHoy = Guid.NewGuid();
        var futura = Guid.NewGuid();
        var contrato = Contrato(primera);
        contrato.AnadirParticipacion(deHoy, hoy);

        FluentActions.Invoking(() => contrato.AnularParticipacion(deHoy, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*se retira, no se anula*", "el día de alta ya cuenta");
        FluentActions.Invoking(() => contrato.AnularParticipacion(Guid.NewGuid(), Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*no participa*");

        // Una Anulada no cuenta como activa: la última que queda no sale.
        contrato.AnadirParticipacion(futura, hoy.AddDays(3));
        contrato.RetirarParticipacion(primera, hoy, Usuario, Ahora);
        contrato.RetirarParticipacion(deHoy, hoy, Usuario, Ahora);
        FluentActions.Invoking(() => contrato.AnularParticipacion(futura, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage("*al menos una Empresa contratista*");

        var cerrado = Contrato(Guid.NewGuid());
        var otra = Guid.NewGuid();
        cerrado.AnadirParticipacion(otra, hoy.AddDays(3));
        cerrado.Finalizar(hoy);
        FluentActions.Invoking(() => cerrado.AnularParticipacion(otra, Usuario, Ahora))
            .Should().Throw<InvalidOperationException>().WithMessage($"*{EstadoContratoAcceso.Finalizado}*");
    }

    [Fact]
    public void Anadir_y_retirar_renuevan_la_Version_del_contrato()
    {
        var segunda = Guid.NewGuid();
        var contrato = Contrato(Guid.NewGuid());
        var inicial = contrato.Version;

        contrato.AnadirParticipacion(segunda, Inicio);
        var trasAnadir = contrato.Version;
        contrato.RetirarParticipacion(segunda, Inicio, Usuario, Ahora);

        trasAnadir.Should().NotBe(inicial, "el cambio vive en otra tabla: sin renovar, EF no comprobaría la concurrencia del contrato");
        contrato.Version.Should().NotBe(trasAnadir);
    }

    /// <summary>
    /// Un contrato con dos participaciones activas (la del alta y <paramref name="segunda"/>) en el estado pedido. La
    /// segunda se añade antes de la transición, cuando el contrato aún está abierto.
    /// </summary>
    private static ContratoAcceso EnEstado(EstadoContratoAcceso estado, Guid primera, out Guid segunda)
    {
        var pendiente = estado is EstadoContratoAcceso.PendienteDeConfirmar or EstadoContratoAcceso.Rechazado;
        var contrato = ContratoAcceso.Crear(Cliente, Guid.NewGuid(), primera, Inicio, Fin, null, pendienteDeConfirmar: pendiente);
        segunda = Guid.NewGuid();
        contrato.AnadirParticipacion(segunda, Inicio);
        switch (estado)
        {
            case EstadoContratoAcceso.Rechazado: contrato.RechazarPorTenantContratista(); break;
            case EstadoContratoAcceso.Suspendido: contrato.Suspender(); break;
            case EstadoContratoAcceso.Finalizado: contrato.Finalizar(Inicio.AddDays(5)); break;
            case EstadoContratoAcceso.Cancelado: contrato.Cancelar(Inicio.AddDays(-1), tieneActividad: false); break;
        }
        contrato.Estado.Should().Be(estado);
        return contrato;
    }
}
