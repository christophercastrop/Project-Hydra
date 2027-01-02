using AngleSharp.Dom;
using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CambiarSuspensionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>Suspender y reanudar un contrato de acceso desde su ficha.</summary>
public partial class ContratosAccesoPantallasTests
{
    private const string Suspender = "Suspender contrato";
    private const string Reanudar = "Reanudar contrato";

    private IRenderedComponent<ContratoAccesoDetalle> AbrirFicha() => Cargada(Render<ContratoAccesoDetalle>(p => p.Add(c => c.Id, ContratoId)));

    private static ContratoAccesoDto ConPrincipal(EstadoContratoAcceso estado = EstadoContratoAcceso.Activo, DateOnly? fin = null,
        Guid? id = null, DateOnly? inicio = null, bool vinculado = true)
    {
        var contrato = Contrato(estado, fin, id, inicio, vinculado);
        return contrato with { Participaciones = [Principal(EstadoParticipacionContrato.Activa, contrato.FechaInicio)] };
    }

    private static ParticipacionContratoAccesoDto Principal(EstadoParticipacionContrato estado, DateOnly alta, DateOnly? retirada = null) =>
        new(Guid.NewGuid(), EmpresaId, estado, alta, retirada);

    private static List<string> Botones(IRenderedComponent<ContratoAccesoDetalle> cut) =>
        cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();

    private static Task PedirAsync(IRenderedComponent<ContratoAccesoDetalle> cut, string accion) =>
        cut.FindAll("button").First(b => b.TextContent.Trim() == accion).ClickAsync(new MouseEventArgs());

    private static IElement Confirmar(IRenderedComponent<ContratoAccesoDetalle> cut, string accion) =>
        cut.FindAll(".modal-pie button").Single(b => b.TextContent.Trim() == accion);

    private static List<string> Consecuencias(IRenderedComponent<ContratoAccesoDetalle> cut) =>
        cut.FindAll("[data-pieza=consecuencias] li").Select(l => l.TextContent.Trim()).ToList();

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, true, false)]
    [InlineData(EstadoContratoAcceso.Suspendido, false, true)]
    [InlineData(EstadoContratoAcceso.PendienteDeConfirmar, false, false)]
    [InlineData(EstadoContratoAcceso.Finalizado, false, false)]
    [InlineData(EstadoContratoAcceso.Cancelado, false, false)]
    [InlineData(EstadoContratoAcceso.Rechazado, false, false)]
    public void Suspender_y_Reanudar_dependen_del_estado_y_no_son_el_boton_primario(
        EstadoContratoAcceso estado, bool suspender, bool reanudar)
    {
        Preparar(ConPrincipal(estado, fin: FinLejano));

        var cut = AbrirFicha();

        Botones(cut).Contains(Suspender).Should().Be(suspender);
        Botones(cut).Contains(Reanudar).Should().Be(reanudar);
        cut.FindAll("button.boton-primario").Select(b => b.TextContent.Trim()).Should().NotContain([Suspender, Reanudar]);
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo)]
    [InlineData(EstadoContratoAcceso.Suspendido)]
    public void Quien_solo_consulta_no_puede_suspender_ni_reanudar(EstadoContratoAcceso estado)
    {
        this.ConRolDeEscritura(Roles.Consulta);
        Preparar(ConPrincipal(estado, fin: FinLejano));

        var cut = AbrirFicha();

        cut.Find("h1").TextContent.Should().Contain("Montajes Moncayo S.L.");
        Botones(cut).Should().NotContain([Suspender, Reanudar]);
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo)]
    [InlineData(EstadoContratoAcceso.Suspendido)]
    public void La_ficha_no_construye_acciones_de_escritura_para_Consulta(EstadoContratoAcceso estado)
    {
        this.ConRolDeEscritura(Roles.Consulta);
        Preparar(ConPrincipal(estado, fin: FinLejano));
        var cabecera = AbrirFicha().FindComponent<CabeceraIdentidad>();

        // La capacidad se comprueba antes de crear el bloque, incluso para «Finalizar».
        var acciones = Render(cabecera.Instance.Acciones!);
        acciones.FindComponents<SoloConEscritura>().Should().BeEmpty();
        acciones.FindAll("button").Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, Suspender)]
    [InlineData(EstadoContratoAcceso.Suspendido, Reanudar)]
    public async Task Al_pasar_a_Consulta_se_cierra_la_confirmacion_sin_cambiar_el_contrato(EstadoContratoAcceso estado, string boton)
    {
        var rol = new RolCambiante();
        Services.AddScoped<AuthenticationStateProvider>(_ => rol);
        var mediador = Preparar(ConPrincipal(estado, fin: FinLejano));
        var cut = AbrirFicha();
        await PedirAsync(cut, boton);
        Confirmar(cut, boton).HasAttribute("disabled").Should().BeFalse();

        await cut.InvokeAsync(() => rol.Cambiar(Roles.Consulta));

        cut.WaitForAssertion(() =>
        {
            cut.FindAll(".modal-pie").Should().BeEmpty();
            cut.Find("h1").TextContent.Should().Contain("Montajes Moncayo S.L.");
            Botones(cut).Should().NotContain([Suspender, Reanudar]);
        });
        mediador.Enviadas.OfType<CambiarSuspensionContratoAccesoCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoContratoAcceso.Activo, Suspender, AccionSuspensionContrato.Suspender)]
    [InlineData(EstadoContratoAcceso.Suspendido, Reanudar, AccionSuspensionContrato.Reanudar)]
    public async Task La_orden_solo_sale_al_confirmar_y_lleva_la_version_leida(
        EstadoContratoAcceso estado, string boton, AccionSuspensionContrato accion)
    {
        var mediador = Preparar(ConPrincipal(estado, fin: FinLejano));
        var cut = AbrirFicha();

        await PedirAsync(cut, boton);
        mediador.Enviadas.OfType<CambiarSuspensionContratoAccesoCommand>().Should().BeEmpty("falta confirmar");
        await Confirmar(cut, boton).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CambiarSuspensionContratoAccesoCommand>().Should().ContainSingle()
            .Which.Should().Be(new CambiarSuspensionContratoAccesoCommand(ContratoId, accion, VersionContrato)));
        cut.WaitForAssertion(() => cut.FindAll(".modal-pie").Should().BeEmpty());
    }

    [Fact]
    public async Task Cancelar_la_confirmacion_no_suspende()
    {
        var mediador = Preparar(ConPrincipal(fin: FinLejano));
        var cut = AbrirFicha();

        await PedirAsync(cut, Suspender);
        await Confirmar(cut, "Cancelar").ClickAsync(new MouseEventArgs());

        cut.FindAll(".modal-pie").Should().BeEmpty();
        mediador.Enviadas.OfType<CambiarSuspensionContratoAccesoCommand>().Should().BeEmpty();
    }

    [Fact]
    public async Task Suspender_dice_lo_que_pasa_con_la_entrada_las_credenciales_la_documentacion_y_el_aviso()
    {
        Preparar(ConPrincipal(fin: FinLejano));
        var cut = AbrirFicha();

        await PedirAsync(cut, Suspender);

        cut.Markup.Should().Contain("no dará acceso al Centro").And.Contain("salvo que otro contrato activo se lo permita");
        Consecuencias(cut).Should().Equal(
            "Quien ya esté dentro podrá registrar su salida.",
            "Las credenciales emitidas no se anulan, pero no servirán para entrar con este contrato. Tampoco podrás emitir ni regenerar credenciales con él.",
            "Dejarás de ver los documentos que recibes por este contrato hasta que lo reanudes. Las copias de los certificados de aptitud ya validados se conservan y se pueden seguir abriendo.",
            "La fecha de fin no cambia.",
            "Montajes Moncayo S.L. no recibirá ningún aviso. En su cuenta verá el contrato como «Suspendido».");
        Confirmar(cut, Suspender).ClassList.Should().Contain("boton-destructivo");
    }

    [Fact]
    public async Task En_un_contrato_general_dice_que_solo_cambia_el_de_esa_Empresa_contratista_y_cuenta_las_que_participan()
    {
        var alta = new DateOnly(2020, 1, 1);
        var raiz = Guid.NewGuid();
        ParticipacionContratoAccesoDto Otra(EstadoParticipacionContrato estado, Guid? padre = null) =>
            new(Guid.NewGuid(), Guid.NewGuid(), estado, alta, null) { ParticipacionPadreId = padre, NivelSubcontratacion = padre is null ? 0 : 1 };
        Preparar(ConPrincipal(fin: FinLejano) with
        {
            ContratoGeneralId = Guid.NewGuid(),
            Participaciones =
            [
                new(raiz, EmpresaId, EstadoParticipacionContrato.Activa, alta, null),
                Otra(EstadoParticipacionContrato.Activa),
                Otra(EstadoParticipacionContrato.Activa, raiz),
                Otra(EstadoParticipacionContrato.Retirada),
            ],
        });
        var cut = AbrirFicha();

        await PedirAsync(cut, Suspender);

        Consecuencias(cut).Should().ContainInOrder(
            "Afecta a las 3 Empresas contratistas que participan en este contrato.",
            "Es el contrato general del Centro: solo se suspende para Montajes Moncayo S.L.; las demás Empresas contratistas asignadas siguen como están.");
    }

    [Fact]
    public async Task La_Empresa_contratista_principal_ya_retirada_no_cuenta_como_afectada()
    {
        var alta = new DateOnly(2020, 1, 1);
        Preparar(ConPrincipal(fin: FinLejano) with
        {
            Participaciones =
            [
                Principal(EstadoParticipacionContrato.Retirada, alta, new DateOnly(2021, 1, 1)),
                new(Guid.NewGuid(), Guid.NewGuid(), EstadoParticipacionContrato.Activa, alta, null),
            ],
        });
        var cut = AbrirFicha();

        await PedirAsync(cut, Suspender);

        cut.Markup.Should().Contain("no da acceso al Centro ahora y tampoco lo dará");
        Consecuencias(cut).Should().Equal(
            "Quien ya esté dentro podrá registrar su salida.",
            "Las credenciales emitidas no se anulan, pero no servirán para entrar con este contrato. Tampoco podrás emitir ni regenerar credenciales con él.",
            "La fecha de fin no cambia.",
            "Montajes Moncayo S.L. no recibirá ningún aviso.");
    }

    public static TheoryData<EstadoParticipacionContrato, DateOnly, DateOnly?, bool> ParticipacionesDeLaPrincipal => new()
    {
        { EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null, true },
        { EstadoParticipacionContrato.Retirada, new DateOnly(2020, 1, 1), new DateOnly(2098, 1, 1), true },
        { EstadoParticipacionContrato.Retirada, new DateOnly(2020, 1, 1), new DateOnly(2021, 1, 1), false },
        { EstadoParticipacionContrato.Activa, new DateOnly(2098, 1, 1), null, false },
        { EstadoParticipacionContrato.Anulada, new DateOnly(2020, 1, 1), null, false },
    };

    [Theory]
    [MemberData(nameof(ParticipacionesDeLaPrincipal))]
    public async Task Reanudar_solo_promete_acceso_si_la_Empresa_contratista_principal_participa_hoy(
        EstadoParticipacionContrato estado, DateOnly alta, DateOnly? retirada, bool daAcceso)
    {
        using var reloj = RelojDePrueba.FijarDia();
        Preparar(ConPrincipal(EstadoContratoAcceso.Suspendido, fin: FinLejano) with { Participaciones = [Principal(estado, alta, retirada)] });
        var cut = AbrirFicha();

        await PedirAsync(cut, Reanudar);

        cut.Markup.Should().Contain(daAcceso
            ? "volverá a dar acceso al Centro"
            : "no dará acceso al Centro mientras esa Empresa contratista no participe en él");
        Consecuencias(cut).Contains("Las credenciales que sigan vigentes volverán a servir.").Should().Be(daAcceso);
    }

    [Theory]
    [InlineData(2021, true, "terminó el 31/12/2021. Volverá a estar activo, pero no dará acceso al Centro hasta que lo renueves y la Empresa contratista participe en él.")]
    [InlineData(2099, false, "volverá a estar activo, pero no dará acceso al Centro hasta que esté vinculado y la Empresa contratista participe en él.")]
    [InlineData(2021, false, "terminó el 31/12/2021. Volverá a estar activo, pero no dará acceso al Centro hasta que lo renueves, esté vinculado y la Empresa contratista participe en él.")]
    public async Task Reanudar_sin_participacion_principal_explica_tambien_el_vencimiento_y_el_vinculo(
        int fin, bool vinculado, string motivos)
    {
        using var reloj = RelojDePrueba.FijarDia();
        Preparar(Contrato(EstadoContratoAcceso.Suspendido, new DateOnly(fin, 12, 31), vinculado: vinculado));
        var cut = AbrirFicha();

        await PedirAsync(cut, Reanudar);

        cut.Find(".modal-cuerpo > p").TextContent.Should().EndWith(motivos);
    }

    [Theory]
    [InlineData(2021, true, "va acabar el 31/12/2021. Tornarà a estar actiu, però no donarà accés al Centre fins que el renovis i l'Empresa contractista hi participi.")]
    [InlineData(2099, false, "tornarà a estar actiu, però no donarà accés al Centre fins que estigui vinculat i l'Empresa contractista hi participi.")]
    [InlineData(2021, false, "va acabar el 31/12/2021. Tornarà a estar actiu, però no donarà accés al Centre fins que el renovis, estigui vinculat i l'Empresa contractista hi participi.")]
    public async Task Reanudar_en_catalan_indica_el_vencimiento_y_la_falta_de_vinculo_y_participacion(
        int fin, bool vinculado, string motivos)
    {
        using var reloj = RelojDePrueba.FijarDia();
        using var _ = new CulturaTemporal("ca-ES");
        Preparar(Contrato(EstadoContratoAcceso.Suspendido, new DateOnly(fin, 12, 31), vinculado: vinculado));
        var cut = AbrirFicha();

        await PedirAsync(cut, "Reprendre contracte");

        cut.Find(".modal-cuerpo > p").TextContent.Should().EndWith(motivos);
    }

    [Theory]
    [InlineData(2020, 2021, true)]
    [InlineData(2098, 2099, true)]
    [InlineData(2020, 2099, false)]
    public async Task Suspender_un_contrato_que_no_da_acceso_no_anuncia_que_lo_pierde(int inicio, int fin, bool vinculado)
    {
        using var reloj = RelojDePrueba.FijarDia();
        Preparar(ConPrincipal(fin: new DateOnly(fin, 12, 31), inicio: new DateOnly(inicio, 1, 1), vinculado: vinculado));
        var cut = AbrirFicha();

        await PedirAsync(cut, Suspender);

        cut.Markup.Should().Contain("no da acceso al Centro ahora y tampoco lo dará").And.NotContain("Sus Trabajadores no podrán entrar");
        Consecuencias(cut).Should().NotContain(c => c.StartsWith("Dejarás de ver"));
    }

    [Fact]
    public async Task En_catalan_la_confirmacion_dice_lo_mismo()
    {
        using var _ = new CulturaTemporal("ca-ES");
        Preparar(ConPrincipal(fin: FinLejano));
        var cut = AbrirFicha();

        await PedirAsync(cut, "Suspendre contracte");

        cut.Markup.Should().Contain("no donarà accés al Centre");
        Consecuencias(cut).Should().HaveCount(5).And.Contain("La data de fi no canvia.")
            .And.Contain("Montajes Moncayo S.L. no rebrà cap avís. Al seu compte veurà el contracte com a «Suspès».");
    }

    [Fact]
    public async Task Al_pasar_a_otra_ficha_con_el_dialogo_abierto_no_se_suspende_ninguno_de_los_dos()
    {
        var otro = Guid.NewGuid();
        var mediador = Preparar(ConPrincipal(fin: FinLejano), ConPrincipal(fin: FinLejano, id: otro));
        var cut = AbrirFicha();

        await PedirAsync(cut, Suspender);
        cut.Render(p => p.Add(c => c.Id, otro));

        cut.WaitForAssertion(() => cut.FindAll(".modal-pie").Should().BeEmpty());
        mediador.Enviadas.OfType<CambiarSuspensionContratoAccesoCommand>().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Al_terminar_la_suspension_de_otra_ficha_la_reanudacion_sigue_en_curso_hasta_recibir_su_respuesta(bool fallaSuspension)
    {
        var otro = Guid.NewGuid();
        var suspension = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reanudacion = new TaskCompletionSource<Result>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mediador = Preparar(new MediadorDePrueba
        {
            Contratos = [ConPrincipal(fin: FinLejano), ConPrincipal(EstadoContratoAcceso.Suspendido, fin: FinLejano, id: otro)],
            CambiarSuspensionAsync = c => c.Id == ContratoId ? suspension.Task : reanudacion.Task,
        });
        var cut = AbrirFicha();
        await PedirAsync(cut, Suspender);
        var primera = Confirmar(cut, Suspender).ClickAsync(new MouseEventArgs());
        var segunda = Task.CompletedTask;
        try
        {
            cut.WaitForAssertion(() => Confirmar(cut, Suspender).HasAttribute("disabled").Should().BeTrue());

            cut.Render(p => p.Add(c => c.Id, otro));
            cut.WaitForAssertion(() => Botones(cut).Should().Contain(Reanudar));
            await PedirAsync(cut, Reanudar);
            segunda = Confirmar(cut, Reanudar).ClickAsync(new MouseEventArgs());
            cut.WaitForAssertion(() => Confirmar(cut, Reanudar).HasAttribute("disabled").Should().BeTrue());
            mediador.Enviadas.OfType<CambiarSuspensionContratoAccesoCommand>().Select(c => c.Id).Should().Equal(ContratoId, otro);

            if (fallaSuspension)
                suspension.SetException(new InvalidOperationException());
            else
                suspension.SetResult(Result.Exito());
            await primera;

            cut.FindAll("[data-pieza=error-accion]").Should().BeEmpty();
            Confirmar(cut, Reanudar).HasAttribute("disabled").Should().BeTrue();
            Confirmar(cut, "Cancelar").HasAttribute("disabled").Should().BeTrue();
        }
        finally
        {
            suspension.TrySetResult(Result.Exito());
            reanudacion.SetResult(Result.Exito());
            await Task.WhenAll(primera, segunda);
        }
        cut.WaitForAssertion(() => cut.FindAll(".modal-pie").Should().BeEmpty());
    }

    [Fact]
    public async Task Sin_vincular_no_habla_de_credenciales_ni_de_la_cuenta_de_la_Empresa_contratista()
    {
        Preparar(ConPrincipal(fin: FinLejano, vinculado: false));
        var cut = AbrirFicha();

        await PedirAsync(cut, Suspender);

        Consecuencias(cut).Should().Equal(
            "Quien ya esté dentro podrá registrar su salida.",
            "La fecha de fin no cambia.",
            "Montajes Moncayo S.L. no recibirá ningún aviso.");
    }

    [Theory]
    [InlineData(2020, 2099, true, "volverá a dar acceso al Centro", true)]
    [InlineData(2020, 2021, true, "no dará acceso al Centro hasta que lo renueves.", false)]
    [InlineData(2020, 2021, false, "no dará acceso al Centro hasta que lo renueves y esté vinculado", false)]
    [InlineData(2098, 2099, true, "dará acceso al Centro desde el", false)]
    [InlineData(2020, 2099, false, "no dará acceso al Centro hasta que esté vinculado", false)]
    public async Task Reanudar_solo_promete_acceso_si_el_contrato_puede_darlo(
        int inicio, int fin, bool vinculado, string esperado, bool sirvenLasCredenciales)
    {
        using var reloj = RelojDePrueba.FijarDia();
        Preparar(ConPrincipal(EstadoContratoAcceso.Suspendido, new DateOnly(fin, 12, 31), inicio: new DateOnly(inicio, 1, 1), vinculado: vinculado));
        var cut = AbrirFicha();

        await PedirAsync(cut, Reanudar);

        cut.Markup.Should().Contain(esperado);
        Consecuencias(cut).Should().Equal(sirvenLasCredenciales
            ? ["Las credenciales que sigan vigentes volverán a servir.", "Montajes Moncayo S.L. no recibirá ningún aviso."]
            : ["Montajes Moncayo S.L. no recibirá ningún aviso."]);
        Confirmar(cut, Reanudar).ClassList.Should().NotContain("boton-destructivo");
    }

    [Fact]
    public async Task Si_otra_persona_ya_lo_suspendio_enseña_el_error_y_no_deja_confirmar_otra_vez()
    {
        var estado = EstadoContratoAcceso.Activo;
        var mediador = Preparar(new MediadorDePrueba
        {
            LeerContratoAsync = _ => Task.FromResult<ContratoAccesoDto?>(ConPrincipal(estado, fin: FinLejano)),
            CambiarSuspensionAsync = _ =>
            {
                estado = EstadoContratoAcceso.Suspendido;
                return Task.FromResult(Result.Fallo(Error.Crear("Prueba.Conflicto", "Otra persona ha cambiado este contrato.")));
            },
        });
        var cut = AbrirFicha();

        await PedirAsync(cut, Suspender);
        await Confirmar(cut, Suspender).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("Otra persona ha cambiado este contrato.");
            Confirmar(cut, Suspender).HasAttribute("disabled").Should().BeTrue();
            Consecuencias(cut).Should().BeEmpty("ya no se va a suspender nada");
        });
        mediador.Enviadas.OfType<CambiarSuspensionContratoAccesoCommand>().Should().ContainSingle();
    }

    [Fact]
    public async Task Si_la_orden_falla_el_dialogo_sigue_abierto_y_se_puede_reintentar()
    {
        Preparar(new MediadorDePrueba
        {
            Contratos = [ConPrincipal(EstadoContratoAcceso.Suspendido, fin: FinLejano)],
            CambiarSuspensionAsync = _ => throw new InvalidOperationException("sin base de datos"),
        });
        var cut = AbrirFicha();

        await PedirAsync(cut, Reanudar);
        await Confirmar(cut, Reanudar).ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() =>
        {
            cut.Markup.Should().Contain("No se pudo completar la acción");
            Confirmar(cut, Reanudar).HasAttribute("disabled").Should().BeFalse();
        });
    }
}
