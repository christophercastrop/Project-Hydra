using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Columna «Estado» del listado de contratos de acceso. Los tests de «contenido y acciones» fijan lo que el listado ya enseñaba
/// antes de pasar el estado a EstadoFila; los de «estado de la fila» fijan la presentación nueva: pastilla de color solo para lo
/// que pide atención, lo correcto en gris con punto y el motivo debajo cuando la fila lo sabe.
/// </summary>
public partial class ContratosAccesoPantallasTests
{
    private static readonly DateOnly FinLejano = DiaDeNegocio.Hoy(TimeProvider.System).AddYears(1);

    private static ContratoAccesoDto ContratoNuevo(EstadoContratoAcceso estado, DateOnly? fin = null, bool vinculado = true) =>
        Contrato(estado, fin ?? FinLejano, Guid.NewGuid(), vinculado: vinculado);

    private static EstadoFila EstadoDe(IRenderedComponent<ContratosAccesoLista> cut, string texto) =>
        cut.FindComponents<EstadoFila>().Single(e => e.Instance.Texto == texto).Instance;

    // ------------------------------------------------------------ Contenido y acciones (lo que ya había)

    [Fact]
    public void El_listado_conserva_las_columnas_y_el_rotulo_de_cada_estado()
    {
        var contratos = new[]
        {
            ContratoNuevo(EstadoContratoAcceso.PendienteDeConfirmar), ContratoNuevo(EstadoContratoAcceso.Activo),
            ContratoNuevo(EstadoContratoAcceso.Suspendido), ContratoNuevo(EstadoContratoAcceso.Finalizado),
            ContratoNuevo(EstadoContratoAcceso.Cancelado), ContratoNuevo(EstadoContratoAcceso.Rechazado),
        };
        Preparar(contratos);

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.FindAll("thead th").Select(t => t.TextContent.Trim()).Should().Equal(
            "Contrato", "Empresas contratistas", "Vigencia", "Límite de Trabajadores", "Estado", "Ficha 360");
        var rotulos = cut.FindAll("tbody tr").Select(f => f.QuerySelector("td.col-estado")!.TextContent).ToList();
        rotulos.Should().HaveCount(6);
        foreach (var rotulo in new[] { "Pendiente de confirmar", "Activo", "Suspendido", "Finalizado", "Cancelado", "Rechazado" })
            rotulos.Should().ContainSingle(t => t.Contains(rotulo), "cada estado sale con su rótulo en la columna Estado");
    }

    // ------------------------------------------------------------ Estado de la fila (EstadoFila)

    [Fact]
    public void Cada_fila_pinta_su_estado_con_EstadoFila_y_ninguna_con_la_pastilla_suelta()
    {
        Preparar(ContratoNuevo(EstadoContratoAcceso.Activo), ContratoNuevo(EstadoContratoAcceso.Finalizado),
            ContratoNuevo(EstadoContratoAcceso.Rechazado));

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.FindComponents<EstadoFila>().Should().HaveCount(3);
        cut.FindAll("tbody tr").Should().OnlyContain(f => f.QuerySelectorAll("td.col-estado").Length == 1);
        foreach (var celda in cut.FindAll("tbody td.col-estado"))
            celda.QuerySelectorAll(".estado-fila").Should().HaveCount(1, "el estado va dentro de EstadoFila, no en una pastilla suelta");
    }

    [Fact]
    public void Un_contrato_Activo_va_sin_pastilla_y_uno_Finalizado_con_pastilla_neutra()
    {
        Preparar(ContratoNuevo(EstadoContratoAcceso.Activo), ContratoNuevo(EstadoContratoAcceso.Finalizado));

        var cut = Cargada(Render<ContratosAccesoLista>());

        var activo = EstadoDe(cut, "Activo");
        var finalizado = EstadoDe(cut, "Finalizado");
        activo.Correcto.Should().BeTrue("lo correcto no lleva color");
        finalizado.Correcto.Should().BeFalse();
        finalizado.Tono.Should().Be(TonoBadge.Neutro);
        (activo.Correcto, activo.Tono).Should().NotBe((finalizado.Correcto, finalizado.Tono), "Activo y Finalizado no pueden verse igual");
        var celdaActivo = cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Activo")).QuerySelector("td.col-estado")!;
        celdaActivo.QuerySelector("[data-pieza=estado-correcto]").Should().NotBeNull("el Activo lleva punto y texto gris");
        var celdaFinalizado = cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Finalizado")).QuerySelector("td.col-estado")!;
        celdaFinalizado.QuerySelector("[data-pieza=estado-correcto]").Should().BeNull("el Finalizado no es «correcto»: lleva pastilla");
    }

    [Fact]
    public void Cada_estado_tiene_su_tono_y_el_motivo_solo_dice_lo_que_la_fila_sabe()
    {
        Preparar(
            ContratoNuevo(EstadoContratoAcceso.PendienteDeConfirmar), ContratoNuevo(EstadoContratoAcceso.Activo),
            ContratoNuevo(EstadoContratoAcceso.Suspendido), ContratoNuevo(EstadoContratoAcceso.Finalizado),
            ContratoNuevo(EstadoContratoAcceso.Cancelado), ContratoNuevo(EstadoContratoAcceso.Rechazado));

        var cut = Cargada(Render<ContratosAccesoLista>());

        var pendiente = EstadoDe(cut, "Pendiente de confirmar");
        pendiente.Correcto.Should().BeFalse();
        pendiente.Tono.Should().Be(TonoBadge.Advertencia);
        pendiente.Motivo.Should().Be("Espera a la Empresa contratista");
        EstadoDe(cut, "Activo").Motivo.Should().BeNull();
        var suspendido = EstadoDe(cut, "Suspendido");
        suspendido.Tono.Should().Be(TonoBadge.Advertencia);
        suspendido.Motivo.Should().BeNull("la fila no sabe por qué se suspendió");
        EstadoDe(cut, "Finalizado").Motivo.Should().BeNull("«Terminó el …» ya está en la columna Vigencia");
        var cancelado = EstadoDe(cut, "Cancelado");
        cancelado.Tono.Should().Be(TonoBadge.Neutro);
        cancelado.Motivo.Should().BeNull("la fila no sabe por qué se canceló");
        var rechazado = EstadoDe(cut, "Rechazado");
        rechazado.Tono.Should().Be(TonoBadge.Peligro);
        rechazado.Motivo.Should().BeNull("la fila no sabe por qué se rechazó");

        foreach (var estado in cut.FindComponents<EstadoFila>().Select(e => e.Instance))
        {
            estado.Motivo.Should().NotBe(estado.Texto, "el motivo nunca repite el rótulo");
            (estado.Motivo ?? string.Empty).Should().NotContainAny("Tenant", "TCE", "Inbound", "Pendiente de confirmar");
        }
    }

    [Fact]
    public void Un_contrato_Pendiente_sin_vincular_dice_que_esta_sin_vincular_y_no_que_espera_a_la_Empresa_contratista()
    {
        Preparar(ContratoNuevo(EstadoContratoAcceso.PendienteDeConfirmar, vinculado: false));

        var cut = Cargada(Render<ContratosAccesoLista>());

        EstadoDe(cut, "Pendiente de confirmar").Motivo.Should().Be("Sin vincular");
        cut.Find("td.col-estado .estado-fila-motivo").TextContent.Should().Be("Sin vincular");
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, "Activo")]
    [InlineData(EstadoContratoAcceso.Suspendido, "Suspendido")]
    public void Un_contrato_propio_abierto_y_sin_vincular_lo_avisa_en_su_fila(EstadoContratoAcceso estado, string rotulo)
    {
        Preparar(ContratoNuevo(estado, vinculado: false));

        var cut = Cargada(Render<ContratosAccesoLista>());

        var fila = EstadoDe(cut, rotulo);
        fila.Correcto.Should().BeFalse("sin vincular, la Empresa contratista no ve el contrato");
        fila.Tono.Should().Be(TonoBadge.Advertencia);
        fila.Motivo.Should().Be("Sin vincular");
        cut.Find("td.col-estado .estado-fila-motivo").TextContent.Should().Be("Sin vincular");
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Finalizado, "Finalizado")]
    [InlineData(EstadoContratoAcceso.Cancelado, "Cancelado")]
    [InlineData(EstadoContratoAcceso.Rechazado, "Rechazado")]
    public void Un_contrato_cerrado_que_nunca_se_vinculo_no_pide_vincularlo(EstadoContratoAcceso estado, string rotulo)
    {
        Preparar(ContratoNuevo(estado, vinculado: false) with { EstaAbierto = false });

        var cut = Cargada(Render<ContratosAccesoLista>());

        EstadoDe(cut, rotulo).Motivo.Should().BeNull();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, TonoBadge.Advertencia)]
    [InlineData(EstadoContratoAcceso.Suspendido, TonoBadge.Advertencia)]
    public void Un_contrato_vivo_cuyo_fin_ya_paso_sin_cerrarse_no_se_pinta_como_correcto(EstadoContratoAcceso estado, TonoBadge tono)
    {
        var vencido = ContratoNuevo(estado, fin: DiaDeNegocio.Hoy().AddDays(-3)) with { VencidoSinCierre = true };
        Preparar(vencido);

        var cut = Cargada(Render<ContratosAccesoLista>());

        var fila = cut.FindComponents<EstadoFila>().Single().Instance;
        fila.Correcto.Should().BeFalse("un Activo con el fin superado pide acción");
        fila.Tono.Should().Be(tono);
        fila.Motivo.Should().Be("Fin superado sin cerrar");
        cut.Find("td.col-estado .estado-fila-motivo").TextContent.Should().Be("Fin superado sin cerrar");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void El_fin_de_una_Participacion_se_avisa_sin_dar_por_vencido_el_general(bool venceLaPrincipal)
    {
        var (primero, segundo) = GeneralDeDosEmpresas();
        var inicio = DiaDeNegocio.Hoy().AddDays(-10);
        ContratoAccesoDto Fila(ContratoAccesoDto contrato, bool vencida) => contrato with
        {
            FechaInicio = inicio,
            FechaFin = vencida ? inicio.AddDays(1) : FinLejano,
            InicioGeneralSiAcotado = vencida ? inicio : null,
            FinGeneralSiAcotado = vencida ? FinLejano : null,
            VencidoSinCierre = vencida
        };
        var mediador = Preparar(Fila(primero, venceLaPrincipal), Fila(segundo, !venceLaPrincipal));
        mediador.NombresPorContrato[segundo.Id] = NombresDeAndamios(segundo.Id);

        var fila = EstadoDe(Cargada(Render<ContratosAccesoLista>()), "Activo");

        fila.Correcto.Should().BeFalse();
        fila.Tono.Should().Be(TonoBadge.Advertencia);
        fila.Motivo.Should().Be("Hay Participaciones vencidas sin cerrar");
    }

    [Fact]
    public void Un_Activo_con_el_fin_contratado_por_delante_sigue_en_gris_aunque_venza_pronto()
    {
        Preparar(ContratoNuevo(EstadoContratoAcceso.Activo, fin: DiaDeNegocio.Hoy().AddDays(5)));

        var cut = Cargada(Render<ContratosAccesoLista>());

        var fila = cut.FindComponents<EstadoFila>().Single().Instance;
        fila.Correcto.Should().BeTrue();
        fila.Motivo.Should().BeNull("«Vence en 5 días» ya sale en la columna Vigencia");
    }

    [Fact]
    public void Quien_solo_consulta_ve_el_mismo_estado_sin_acciones_de_escritura()
    {
        this.ConRolDeEscritura(Roles.Consulta);
        Preparar(ContratoNuevo(EstadoContratoAcceso.PendienteDeConfirmar));

        var cut = Cargada(Render<ContratosAccesoLista>());

        EstadoDe(cut, "Pendiente de confirmar").Motivo.Should().Be("Espera a la Empresa contratista");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Dar de alta contrato");
    }
}
