using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Credenciales;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.Validacion;
using CaeManager.Web.Features.Inbound.Validacion.Pages;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

/// <summary>
/// Credenciales de los Trabajadores de un contrato de acceso para el Gestor CAE (maqueta «Acceso a Centros · confirmar, asignar y
/// emitir», tableros 3.1, 3.3, 3.4 y 3.5): estados de la fila, sin permiso, vacío, error de lectura, y emitir, regenerar y
/// revocar con sus errores. La autoridad es de los Commands (CredencialesAccesoTests); aquí se fija qué pide la pantalla y qué
/// enseña con cada respuesta.
/// </summary>
public class PanelCredencialesContratoTests : BunitContext
{
    private static readonly Guid ContratoId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid TenantTec = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly DateTime Leido = new(2026, 12, 5, 7, 5, 0, DateTimeKind.Utc);

    private static readonly Guid Ivan = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid Sara = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    private static readonly Guid Jorge = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly Guid Elena = Guid.Parse("cccccccc-0000-0000-0000-000000000004");
    private static readonly Guid Marina = Guid.Parse("cccccccc-0000-0000-0000-000000000005");
    private static readonly Guid CredencialSara = Guid.Parse("dddddddd-0000-0000-0000-000000000001");
    private static readonly Guid VersionSara = Guid.Parse("eeeeeeee-0000-0000-0000-000000000001");

    private readonly MediadorDePrueba _mediador = new();

    public PanelCredencialesContratoTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
    }

    private static CredencialResumenDto Emitida(Guid id, int serie) =>
        new(id, EstadoCredencialAcceso.Emitida, serie, Leido.AddDays(-3), null, null, null,
            id == CredencialSara ? VersionSara : Guid.NewGuid());

    private static CredencialResumenDto Revocada(int serie) =>
        new(Guid.NewGuid(), EstadoCredencialAcceso.Revocada, serie, Leido.AddDays(-30), new DateTime(2026, 11, 28, 9, 0, 0, DateTimeKind.Utc),
            MotivoRevocacionCredencial.PerdidaOExtravio, null, Guid.NewGuid());

    /// <summary>Con una credencial Emitida, la lectura ofrece regenerar y revocar salvo que se diga otra cosa (R4-01).</summary>
    private static TrabajadorCredencialDto Fila(
        Guid trabajador, string nombre, EstadoAptitudInbound? acceso, CredencialResumenDto? credencial, bool validado = true,
        bool? regenerar = null, bool? revocar = null, bool? emitir = null)
    {
        var emitida = credencial is { Estado: EstadoCredencialAcceso.Emitida };
        return new(TenantTec, trabajador, nombre, validado, acceso, credencial,
            emitir ?? (validado && !emitida), regenerar ?? emitida, revocar ?? emitida);
    }

    /// <summary>La ficha del tablero 3.1: sin emitir, emitida, revocada, en tolerancia y sin documentos validados.</summary>
    private static CredencialesContratoDto Ficha(bool puedeGestionar = true) => new(puedeGestionar, Leido,
    [
        Fila(Ivan, "Iván Sanz Lacasa", EstadoAptitudInbound.NoApto, null),
        Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Emitida(CredencialSara, 1)),
        Fila(Jorge, "Jorge Ibáñez Royo", EstadoAptitudInbound.Apto, Revocada(2)),
        Fila(Elena, "Elena Marco Usón", EstadoAptitudInbound.EnTolerancia, Emitida(Guid.NewGuid(), 2)),
        Fila(Marina, "Marina Español Cabrera", null, null, validado: false),
    ]);

    private IRenderedComponent<PanelCredencialesContrato> Panel()
    {
        var cut = Render<PanelCredencialesContrato>(p => p
            .Add(c => c.ContratoId, ContratoId)
            .Add(c => c.Empresa, "Montajes Moncayo S.L."));
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        return cut;
    }

    private static AngleSharp.Dom.IElement FilaDe(IRenderedComponent<PanelCredencialesContrato> cut, Guid trabajador) =>
        cut.Find($"tr[data-trabajador='{trabajador}']");

    private static Task PulsarAsync(IRenderedComponent<PanelCredencialesContrato> cut, string texto) =>
        cut.FindAll("button").Last(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    // ------------------------------------------------------------ Tablero 3.1: la ficha

    [Fact]
    public void Cada_fila_dice_su_acceso_de_hoy_y_su_credencial_y_ofrece_la_accion_que_le_toca()
    {
        _mediador.Lectura = Ficha();

        var cut = Panel();

        cut.Find("[data-pieza=credenciales-alcance]").TextContent.Should()
            .Contain("La entrada se comprueba en cada Centro").And.Contain("El carné lo gestiona Montajes Moncayo S.L. en «Carnés de mis trabajadores»").And.NotContain("descarga")
            .And.Contain("«Hoy en el Centro» se calcula solo con los contratos que puedes ver").And.NotContain("vale en todos los Centros");
        // Cada aclaración va en su línea con un salto del propio marcado: sin él saldría pegada a la etiqueta anterior.
        var aclaraciones = cut.FindAll("td > .inbound-secundario").Where(e => e.PreviousElementSibling is not null).ToList();
        aclaraciones.Should().NotBeEmpty();
        aclaraciones.Should().OnlyContain(e => e.PreviousElementSibling!.NodeName == "BR");
        cut.FindAll("th").Select(t => t.TextContent).Should().Equal("Trabajador", "Hoy en el Centro", "Credencial", "Acciones");

        var ivan = FilaDe(cut, Ivan);
        ivan.TextContent.Should().Contain("No apto").And.Contain("Sin emitir");
        ivan.QuerySelector("button")!.TextContent.Trim().Should().Be("Emitir credencial");
        ivan.QuerySelector("button")!.HasAttribute("disabled").Should().BeFalse();

        var sara = FilaDe(cut, Sara);
        sara.TextContent.Should().Contain("Apto").And.NotContain("Puede entrar").And.Contain("Emitida · serie 1").And.NotContain("Emitir credencial");
        sara.QuerySelector("button[aria-haspopup=menu]")!.GetAttribute("aria-label").Should().Be("Más acciones de la credencial de Sara Lahoz Pérez");

        FilaDe(cut, Jorge).TextContent.Should().Contain("Apto").And.Contain("Falta una credencial vigente").And.Contain("Revocada").And.Contain("28/11/2026 · pérdida o extravío").And.Contain("Emitir credencial");
        FilaDe(cut, Elena).TextContent.Should().Contain("En tolerancia").And.Contain("Emitida · serie 2");

        var marina = FilaDe(cut, Marina);
        marina.TextContent.Should().Contain("hace falta al menos un documento validado del Trabajador en este contrato").And.Contain("—");
        marina.QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue("sin ningún documento validado no se le puede emitir");

        cut.Find(".lista-pie").TextContent.Should().Contain("5 de 5 Trabajadores").And.Contain("Datos de las 08:05");
        _mediador.Enviadas.OfType<ObtenerCredencialesContratoAccesoQuery>().Should().ContainSingle().Which.ContratoAccesoId.Should().Be(ContratoId);
    }

    [Fact]
    public async Task Antes_de_emitir_se_avisa_de_que_no_esta_apto_y_se_puede_emitir_igual()
    {
        _mediador.Lectura = Ficha();
        var cut = Panel();

        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        cut.Find("[data-pieza=aviso-no-apto]").TextContent.Should().Contain("Iván Sanz Lacasa no está apto hoy");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Emitir credencial").HasAttribute("disabled").Should().BeFalse("avisa, no impide");
    }

    [Fact]
    public async Task A_quien_esta_apto_se_le_emite_sin_aviso()
    {
        _mediador.Lectura = Ficha();
        var cut = Panel();

        await FilaDe(cut, Jorge).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain("Emitir credencial a Jorge Ibáñez Royo");
        cut.FindAll("[data-pieza=aviso-no-apto]").Should().BeEmpty();

        _mediador.Lectura = new CredencialesContratoDto(true, Leido,
            [Fila(Jorge, "Jorge Ibáñez Royo", EstadoAptitudInbound.NoApto, Revocada(2))]);
        cut.Render(p => p.Add(c => c.Revision, 1));
        cut.WaitForAssertion(() => cut.Find("[role=dialog] [data-pieza=aviso-no-apto]").TextContent
            .Should().Contain("Jorge Ibáñez Royo no está apto hoy"));

        _mediador.Lectura = Ficha();
        cut.Render(p => p.Add(c => c.Revision, 2));
        cut.WaitForAssertion(() =>
        {
            cut.Find("[role=dialog]").TextContent.Should().Contain("Emitir credencial a Jorge Ibáñez Royo");
            cut.FindAll("[data-pieza=aviso-no-apto]").Should().BeEmpty();
        });
    }

    [Fact]
    public async Task Regenerar_y_revocar_viven_en_el_menu_de_la_fila_con_la_serie_vigente()
    {
        _mediador.Lectura = Ficha();
        var cut = Panel();

        await FilaDe(cut, Sara).QuerySelector("button[aria-haspopup=menu]")!.ClickAsync(new MouseEventArgs());

        var menu = cut.Find("[role=menu]");
        menu.GetAttribute("aria-label").Should().Be("Credencial · serie 1");
        menu.QuerySelectorAll("[role=menuitem]").Select(i => i.TextContent.Trim()).Should().Equal("Regenerar credencial", "Revocar credencial");
    }

    /// <summary>
    /// R4-01: la lectura dice qué acepta el Command. Una credencial Emitida que sostiene otra Asignación de Cartera no ofrece ni
    /// regenerar ni revocar (sin menú y sin «Emitir credencial»). Sin aviso de reemisión ni validación pendiente, si solo cabe revocar, el menú solo lleva revocar.
    /// </summary>
    [Fact]
    public async Task El_menu_de_la_fila_solo_ofrece_las_acciones_que_la_lectura_permite()
    {
        _mediador.Lectura = new CredencialesContratoDto(true, Leido,
        [
            Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Emitida(CredencialSara, 1), regenerar: false, revocar: false),
            Fila(Elena, "Elena Marco Usón", EstadoAptitudInbound.Apto, Emitida(Guid.NewGuid(), 2), regenerar: false, revocar: true),
        ]);
        var cut = Panel();

        var sara = FilaDe(cut, Sara);
        sara.TextContent.Should().Contain("Emitida · serie 1");
        sara.QuerySelectorAll("button").Should().BeEmpty("ni menú ni «Emitir credencial»: la credencial está Emitida y no es de su cartera");

        await FilaDe(cut, Elena).QuerySelector("button[aria-haspopup=menu]")!.ClickAsync(new MouseEventArgs());
        cut.Find("[role=menu]").QuerySelectorAll("[role=menuitem]").Select(i => i.TextContent.Trim()).Should().Equal("Revocar credencial");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_fin_de_la_relacion_solo_se_ofrece_si_la_lectura_lo_permite_y_va_con_el_contrato_de_la_ficha(bool terminado)
    {
        _mediador.Lectura = new CredencialesContratoDto(true, Leido,
        [
            Fila(Sara, "Sara Lahoz Pérez", null, Emitida(CredencialSara, 1), regenerar: false) with { RevisarRevocacionPorFin = terminado },
        ]);
        var cut = Panel();
        await FilaDe(cut, Sara).QuerySelector("button[aria-haspopup=menu]")!.ClickAsync(new MouseEventArgs());
        await cut.Find("[role=menu] [role=menuitem]").ClickAsync(new MouseEventArgs());

        var fin = cut.FindAll("[data-pieza=motivos-revocacion] input")
            .SingleOrDefault(i => i.GetAttribute("value") == nameof(MotivoRevocacionCredencial.FinDeLaRelacion));
        if (!terminado)
        {
            fin.Should().BeNull("el Command lo rechazaría");
            cut.FindAll("[data-pieza=motivos-revocacion] input").Should().HaveCount(3);
            return;
        }

        await fin!.ChangeAsync(new ChangeEventArgs { Value = nameof(MotivoRevocacionCredencial.FinDeLaRelacion) });
        await PulsarAsync(cut, "Revocar credencial");

        _mediador.Enviadas.OfType<RevocarCredencialCommand>().Should().ContainSingle()
            .Which.Should().Be(new RevocarCredencialCommand(CredencialSara, MotivoRevocacionCredencial.FinDeLaRelacion, VersionSara)
            {
                ContratoFinalizadoId = ContratoId
            });
    }

    /// <summary>
    /// Si la relectura que sigue a un fallo ya no permite «Fin de la relación», el diálogo lo retira. No elige otro motivo por el
    /// Gestor CAE: pide uno y, con él, vuelve a enviar la versión que se vio, no la releída. Si la relectura lo sigue permitiendo, o el motivo
    /// elegido es otro, lo elegido se conserva.
    /// </summary>
    [Theory]
    [InlineData(MotivoRevocacionCredencial.FinDeLaRelacion, false)]
    [InlineData(MotivoRevocacionCredencial.FinDeLaRelacion, false, true)]
    [InlineData(MotivoRevocacionCredencial.FinDeLaRelacion, true)]
    [InlineData(MotivoRevocacionCredencial.UsoIndebido, false)]
    public async Task Tras_una_relectura_el_dialogo_solo_conserva_el_motivo_que_la_fila_permite(
        MotivoRevocacionCredencial elegido, bool sigue, bool cancela = false)
    {
        CredencialesContratoDto Lectura(bool terminado, Guid version) => new(true, Leido,
            [Fila(Sara, "Sara Lahoz Pérez", null, Emitida(CredencialSara, 1) with { Version = version }, regenerar: false) with { RevisarRevocacionPorFin = terminado }]);
        _mediador.Lectura = Lectura(true, VersionSara);
        _mediador.RespuestaRevocar = Result.Fallo(CredencialAccesoErrores.NoEncontrada);
        _mediador.TrasComando = () => _mediador.Lectura = Lectura(sigue, Guid.NewGuid());
        var cut = Panel();
        await AbrirMenuYElegirAsync(cut, Sara, "Revocar credencial");
        AngleSharp.Dom.IElement? Opcion(MotivoRevocacionCredencial motivo) =>
            cut.FindAll("[data-pieza=motivos-revocacion] input").SingleOrDefault(i => i.GetAttribute("value") == motivo.ToString());
        AngleSharp.Dom.IElement Revocar() => cut.FindAll("button").Last(b => b.TextContent.Trim() == "Revocar credencial");
        await Opcion(elegido)!.ChangeAsync(new ChangeEventArgs { Value = elegido.ToString() });

        await Revocar().ClickAsync(new MouseEventArgs());

        cut.Markup.Should().Contain(CredencialAccesoErrores.NoEncontrada.Mensaje, "el fallo se sigue viendo");
        (Opcion(MotivoRevocacionCredencial.FinDeLaRelacion) is not null).Should().Be(sigue);
        var retirado = elegido == MotivoRevocacionCredencial.FinDeLaRelacion && !sigue;
        Revocar().HasAttribute("disabled").Should().Be(retirado);
        cut.FindAll("[data-pieza=motivos-revocacion] input[checked]").Select(i => i.GetAttribute("value"))
            .Should().Equal(retirado ? [] : new[] { elegido.ToString() });
        if (!retirado)
            return;

        Revocar().GetAttribute("title").Should().Contain("Elige otro motivo");
        if (cancela)
        {
            await PulsarAsync(cut, "Cancelar");
            cut.Markup.Should().NotContain("¿Descartar cambios?", "no queda nada elegido que descartar");
            cut.FindAll("[data-pieza=motivos-revocacion]").Should().BeEmpty();
            return;
        }

        await Opcion(MotivoRevocacionCredencial.Otro)!.ChangeAsync(new ChangeEventArgs { Value = nameof(MotivoRevocacionCredencial.Otro) });
        await Revocar().ClickAsync(new MouseEventArgs());
        _mediador.Enviadas.OfType<RevocarCredencialCommand>().Should().HaveCount(2).And.Subject.Last()
            .Should().Be(new RevocarCredencialCommand(CredencialSara, MotivoRevocacionCredencial.Otro, VersionSara),
                "la versión es la que se vio al abrir el diálogo, aunque la relectura traiga otra");
    }

    [Fact]
    public async Task Emitir_sin_confirmacion_cierra_el_dialogo_avisa_y_relee_sin_invitar_a_repetir()
    {
        _mediador.Lectura = Ficha();
        _mediador.AlEmitir = () => throw new ConfirmacionDeComandoInciertaException(new TimeoutException());
        var cut = Panel();
        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        await PulsarAsync(cut, "Emitir credencial");

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
        aviso.Mensaje.Should().StartWith("No hemos podido confirmar");
        aviso.Tono.Should().Be(TonoToast.Advertencia);
        cut.Markup.Should().NotContain("Inténtalo de nuevo");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        _mediador.Enviadas.OfType<ObtenerCredencialesContratoAccesoQuery>().Should().HaveCount(2);
    }

    public enum TrasReleer
    {
        SinPermisoEnLaFila,
        Revocada,
        OtraCredencial,
        SinFila,
        SinGestion,
        SinLectura,
    }

    private const string EmitirAccion = "Emitir credencial";
    private const string RegenerarAccion = "Regenerar credencial";
    private const string RevocarAccion = "Revocar credencial";

    private static readonly string[] Acciones = [EmitirAccion, RegenerarAccion, RevocarAccion];

    public static TheoryData<string, TrasReleer> AccionPorTrasReleer => CadaAccionCon<TrasReleer>();

    public static TheoryData<string, Coincidencia> AccionPorCoincidencia => CadaAccionCon<Coincidencia>();

    private static TheoryData<string, T> CadaAccionCon<T>() where T : struct, Enum
    {
        var datos = new TheoryData<string, T>();
        foreach (var accion in Acciones)
            foreach (var valor in Enum.GetValues<T>())
                datos.Add(accion, valor);
        return datos;
    }

    /// <summary>La ficha con una sola fila en la que cabe la acción, o lo que ve la relectura cuando ya no cabe.</summary>
    private static CredencialesContratoDto? LecturaPara(string accion, TrasReleer? caso = null)
    {
        var emite = accion == EmitirAccion;
        var admite = Fila(Sara, "Sara Lahoz Pérez", null, emite ? null : Emitida(CredencialSara, 1));
        TrabajadorCredencialDto[] filas = caso switch
        {
            null or TrasReleer.SinGestion => [admite],
            TrasReleer.SinPermisoEnLaFila => [admite with { PuedeEmitir = false, PuedeRegenerar = false, PuedeRevocar = false }],
            TrasReleer.Revocada => [Fila(Sara, "Sara Lahoz Pérez", null, Revocada(1) with { Id = CredencialSara }, emitir: false)],
            TrasReleer.OtraCredencial => [Fila(Sara, "Sara Lahoz Pérez", null, Emitida(Guid.NewGuid(), 2))],
            _ => [],
        };
        return caso == TrasReleer.SinLectura ? null : new CredencialesContratoDto(caso != TrasReleer.SinGestion, Leido, filas);
    }

    private async Task<IRenderedComponent<PanelCredencialesContrato>> DialogoQueVaAFallarAsync(string accion, Error error)
    {
        _mediador.Lectura = LecturaPara(accion);
        _mediador.RespuestaEmitir = Result.Fallo<Guid>(error);
        _mediador.RespuestaRegenerar = Result.Fallo<int>(error);
        _mediador.RespuestaRevocar = Result.Fallo(error);
        var cut = Panel();
        if (accion == EmitirAccion)
            await FilaDe(cut, Sara).QuerySelector("button")!.ClickAsync(new MouseEventArgs());
        else
            await AbrirMenuYElegirAsync(cut, Sara, accion);
        return cut;
    }

    private void SoloQuedaElAviso(IRenderedComponent<PanelCredencialesContrato> cut, string error)
    {
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        cut.WaitForAssertion(() => Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle("el error se enseña una vez y no se pierde"));
        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Single();
        aviso.Mensaje.Should().Be(error);
        aviso.Tono.Should().Be(TonoToast.Error);
        aviso.TextoAccion.Should().BeNull();
    }

    /// <summary>Emitir, regenerar y revocar: si la relectura que sigue al fallo ya no admite la acción, no queda dónde reintentar.</summary>
    [Theory]
    [MemberData(nameof(AccionPorTrasReleer))]
    public async Task Si_la_fila_releida_ya_no_admite_la_accion_el_dialogo_se_cierra_y_el_error_va_a_un_aviso(
        string accion, TrasReleer caso)
    {
        var cut = await DialogoQueVaAFallarAsync(accion, CredencialAccesoErrores.EstadoNoAdmite);
        _mediador.TrasComando = () => _mediador.Lectura = LecturaPara(accion, caso);

        await PulsarAsync(cut, accion);

        SoloQuedaElAviso(cut, CredencialAccesoErrores.EstadoNoAdmite.Mensaje);
    }

    [Theory]
    [InlineData(EmitirAccion)]
    [InlineData(RegenerarAccion)]
    [InlineData(RevocarAccion)]
    public async Task Si_la_fila_releida_admite_la_accion_el_dialogo_sigue_abierto_con_el_error(string accion)
    {
        var cut = await DialogoQueVaAFallarAsync(accion, CredencialAccesoErrores.NoEncontrada);

        await PulsarAsync(cut, accion);

        cut.WaitForAssertion(() => cut.Find("[role=dialog] .alerta-formulario").TextContent.Should().Contain(CredencialAccesoErrores.NoEncontrada.Mensaje));
        cut.FindAll("button").Last(b => b.TextContent.Trim() == accion).HasAttribute("disabled").Should().BeFalse();
        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty("el error ya se ve en el diálogo");
    }

    public enum Coincidencia
    {
        TerminaConLaOrdenEnVuelo,
        TerminaAntesQueLaPropia,
        TerminaDespuesQueLaPropia,
    }

    /// <summary>
    /// La ficha se relee desde fuera mientras la acción falla, y esa otra lectura ya no admite la acción. Termine cuando termine,
    /// el diálogo se cierra y el error se enseña una vez.
    /// </summary>
    [Theory]
    [MemberData(nameof(AccionPorCoincidencia))]
    public async Task El_error_no_se_pierde_aunque_otra_relectura_coincida(
        string accion, Coincidencia orden)
    {
        var cut = await DialogoQueVaAFallarAsync(accion, CredencialAccesoErrores.EstadoNoAdmite);
        var comando = new TaskCompletionSource();
        var propia = new TaskCompletionSource();
        var ajena = new TaskCompletionSource();
        var lecturas = new Queue<Task>(orden == Coincidencia.TerminaConLaOrdenEnVuelo ? [ajena.Task, propia.Task] : [propia.Task, ajena.Task]);
        using var empiezaLectura = new SemaphoreSlim(0);
        _mediador.Espera = peticion =>
        {
            if (peticion is not ObtenerCredencialesContratoAccesoQuery)
                return comando.Task;
            var puerta = lecturas.Dequeue();
            empiezaLectura.Release();
            return puerta;
        };
        async Task EmpiezaUnaLecturaAsync() =>
            (await empiezaLectura.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue("control: la lectura ha empezado y está retenida");
        async Task ReleerDesdeFueraAsync()
        {
            _mediador.Lectura = LecturaPara(accion, TrasReleer.SinPermisoEnLaFila);
            cut.Render(p => p.Add(c => c.Revision, 1));
            await EmpiezaUnaLecturaAsync();
        }

        var pulsacion = PulsarAsync(cut, accion);
        if (orden == Coincidencia.TerminaConLaOrdenEnVuelo)
        {
            await ReleerDesdeFueraAsync();
            ajena.SetResult();
            cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
            Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty("la orden aún no ha fallado");
            comando.SetResult();
            propia.SetResult();
            await pulsacion;
        }
        else
        {
            comando.SetResult();
            await EmpiezaUnaLecturaAsync();
            await ReleerDesdeFueraAsync();
            if (orden == Coincidencia.TerminaAntesQueLaPropia)
            {
                ajena.SetResult();
                cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
                propia.SetResult();
                await pulsacion;
            }
            else
            {
                propia.SetResult();
                await pulsacion;
                cut.FindAll("[role=dialog]").Should().ContainSingle("control: la lectura propia quedó superada y no decide");
                ajena.SetResult();
            }
        }

        SoloQuedaElAviso(cut, CredencialAccesoErrores.EstadoNoAdmite.Mensaje);
    }

    /// <summary>«Ya emitida» no relee: si otra lectura cerró la confirmación antes de la respuesta, también va a un aviso.</summary>
    [Fact]
    public async Task Ya_emitida_con_la_confirmacion_cerrada_por_otra_lectura_va_a_un_aviso()
    {
        var cut = await DialogoQueVaAFallarAsync(EmitirAccion, CredencialAccesoErrores.YaEmitida);
        var comando = new TaskCompletionSource();
        _mediador.Espera = peticion => peticion is EmitirCredencialCommand ? comando.Task : Task.CompletedTask;
        var pulsacion = PulsarAsync(cut, EmitirAccion);
        _mediador.Lectura = LecturaPara(RevocarAccion);
        cut.Render(p => p.Add(c => c.Revision, 1));
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());

        comando.SetResult();
        await pulsacion;

        SoloQuedaElAviso(cut, "No se ha podido emitir la credencial");
    }

    // ------------------------------------------------------------ Tablero 3.5: estados

    [Fact]
    public void Sin_permiso_de_gestion_ve_las_credenciales_sin_acciones_y_con_el_motivo_escrito()
    {
        _mediador.Lectura = Ficha(puedeGestionar: false);

        var cut = Panel();

        cut.Find("[data-pieza=credenciales-sin-permiso] span").TextContent.Should()
            .Be("Puedes consultar las credenciales, pero emitirlas, regenerarlas y revocarlas requiere el permiso de gestión de Valida. Pídeselo a un Gestor CAE con ese permiso.");
        cut.FindAll("th").Select(t => t.TextContent).Should().Equal("Trabajador", "Credencial");
        cut.FindAll("tbody button").Should().BeEmpty("no ve botones, ni deshabilitados, en cada fila");
        cut.FindAll("[data-pieza=credenciales-alcance]").Should().BeEmpty();
        FilaDe(cut, Sara).TextContent.Should().Contain("Emitida · serie 1");
    }

    [Fact]
    public async Task Sin_Trabajadores_lo_dice_y_lleva_a_Por_validar()
    {
        AddAuthorization().SetAuthorized("gestora@tce.es").SetRoles(Roles.GestorCae);
        _mediador.Lectura = new CredencialesContratoDto(true, Leido, []);
        var cut = Panel();

        cut.Markup.Should().Contain("Todavía no hay Trabajadores a los que emitir credencial")
            .And.Contain("Aparecerán cuando Montajes Moncayo S.L. los asigne a este contrato de acceso y tengan algún documento validado.");
        await PulsarAsync(cut, "Abrir Documentos por validar");

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith("/inbound/validacion");
    }

    /// <summary>
    /// «Por validar» exige los roles de su ruta: Consulta, Control de acceso o un usuario sin rol no la abren, y el estado vacío
    /// no se la ofrece aunque la lectura diga que gestiona.
    /// </summary>
    [Theory]
    [InlineData(Roles.Consulta)]
    [InlineData(Roles.ControlAcceso)]
    [InlineData(null)]
    public void Sin_un_rol_de_la_ruta_de_Por_validar_el_estado_vacio_no_la_ofrece(string? rol)
    {
        var autorizacion = AddAuthorization().SetAuthorized("consulta@tce.es");
        if (rol is not null)
            autorizacion.SetRoles(rol);
        _mediador.Lectura = new CredencialesContratoDto(true, Leido, []);

        var cut = Panel();

        cut.Markup.Should().Contain("Todavía no hay Trabajadores a los que emitir credencial");
        cut.FindAll("button").Should().BeEmpty();
    }

    [Fact]
    public void Los_roles_que_ofrecen_Por_validar_son_los_de_su_ruta()
    {
        var ruta = typeof(DocumentosPorValidar).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Cast<AuthorizeAttribute>().Single();

        ruta.Roles.Should().Be(ArchivoValidacionInboundEndpoints.RolesQueValidan);
    }

    [Fact]
    public async Task Si_la_lectura_falla_o_no_se_ve_lo_dice_y_deja_reintentar()
    {
        _mediador.Lectura = null;
        var cut = Panel();

        cut.Markup.Should().Contain("No se pudieron cargar las credenciales").And.Contain("Reintentar");
        cut.FindAll("table").Should().BeEmpty();

        _mediador.Lectura = Ficha();
        await PulsarAsync(cut, "Reintentar");

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(5));
    }

    // ------------------------------------------------------------ Tablero 3.3: emitir

    [Fact]
    public async Task Emitir_confirma_con_los_datos_del_Trabajador_envia_el_comando_y_la_fila_enseña_la_serie_emitida()
    {
        _mediador.Lectura = Ficha();
        var cut = Panel();

        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("Credencial de acceso").And.Contain("Emitir credencial a Iván Sanz Lacasa")
            .And.Contain("Montajes Moncayo S.L.").And.Contain("Nueva, serie 1")
            .And.Contain("los Centros con la fecha hasta la que vale en cada uno y el código QR")
            .And.Contain("Nunca su documento de identidad ni datos médicos.").And.NotContain("plantilla")
            .And.Contain("TALVEG no envía el carné al Trabajador: lo gestiona Montajes Moncayo S.L. en «Carnés de mis trabajadores».")
            .And.Contain("Emitir o descargar el carné no cuenta como presencia");
        _mediador.Enviadas.OfType<EmitirCredencialCommand>().Should().BeEmpty("abrir el diálogo no emite");

        _mediador.AlEmitir = () => _mediador.Lectura = Ficha() with
        {
            Trabajadores = [Fila(Ivan, "Iván Sanz Lacasa", EstadoAptitudInbound.NoApto, Emitida(_mediador.RespuestaEmitir.Valor, 1))],
        };
        await PulsarAsync(cut, "Emitir credencial");

        _mediador.Enviadas.OfType<EmitirCredencialCommand>().Should().ContainSingle().Which.Should().Be(new EmitirCredencialCommand(TenantTec, Ivan));
        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Credencial emitida"));
        cut.Find("[data-pieza=credencial-emitida]").TextContent.Should().Contain("Iván Sanz Lacasa");

        await PulsarAsync(cut, "Volver al contrato de acceso");
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        FilaDe(cut, Ivan).TextContent.Should().Contain("Emitida · serie 1");
    }

    /// <summary>Lo que los textos garantizan, en los dos idiomas: de dónde sale la aptitud, quién gestiona el carné y qué se ha confirmado.</summary>
    [Theory]
    [InlineData("es-ES", "«Hoy en el Centro» se calcula solo con los contratos que puedes ver.",
        "Iván Sanz Lacasa no está apto hoy en este Centro según los contratos que puedes ver. Puedes emitir la credencial. En portería se comprueba si puede entrar en ese momento.",
        "El carné lo gestiona Montajes Moncayo S.L. en «Carnés de mis trabajadores».",
        "TALVEG no envía el carné al Trabajador: lo gestiona Montajes Moncayo S.L. en «Carnés de mis trabajadores».",
        "Emitir credencial", "Credencial emitida", "Se ha emitido la credencial de acceso. Consulta su estado en el contrato.", "descarga", "vigente")]
    [InlineData("ca-ES", "«Avui al Centre» es calcula només amb els contractes que pots veure.",
        "Avui, Iván Sanz Lacasa no consta com a apte en aquest Centre segons els contractes que pots veure. Pots emetre la credencial. A porteria es comprova si pot entrar en aquell moment.",
        "El carnet el gestiona Montajes Moncayo S.L. a «Carnets dels meus treballadors».",
        "TALVEG no envia el carnet al Treballador: el gestiona Montajes Moncayo S.L. a «Carnets dels meus treballadors».",
        "Emetre credencial", "Credencial emesa", "S'ha emès la credencial d'accés. Consulta'n l'estat al contracte.", "descarrega", "vigent")]
    public async Task El_aviso_la_confirmacion_y_el_resultado_de_emitir_garantizan_lo_mismo_en_los_dos_idiomas(
        string cultura, string visibles, string aviso, string gestion, string noEnvia, string emitir, string emitida, string resultado, string descarga, string vigente)
    {
        using var _ = new CulturaTemporal(cultura);
        _mediador.Lectura = Ficha();
        var cut = Panel();
        cut.Find("[data-pieza=credenciales-alcance]").TextContent.Should().Contain(visibles).And.Contain(gestion).And.NotContain(descarga);

        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());
        cut.FindAll("[role=dialog] li").Select(li => li.TextContent.Trim()).Should().Contain(noEnvia);
        cut.Find("[role=dialog] [data-pieza=aviso-no-apto]").TextContent.Should().Contain(aviso);

        await PulsarAsync(cut, emitir);

        cut.WaitForAssertion(() => cut.Find("[role=dialog] h2").TextContent.Should().Be(emitida));
        cut.Find("[role=dialog]").TextContent.Should().Contain(resultado).And.NotContainAny(descarga, vigente, "serie", "sèrie");
    }

    [Fact]
    public async Task Tras_una_revocada_la_emision_nueva_lleva_la_serie_siguiente()
    {
        _mediador.Lectura = Ficha();
        var cut = Panel();

        await FilaDe(cut, Jorge).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog]").TextContent.Should().Contain("Nueva, serie 3", "decisiones n.º 12 y 13: otra serie, nunca la de la revocada");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ya_emitida_o_un_cambio_simultaneo_no_pisa_nada_y_pide_actualizar_la_ficha(bool yaEmitida)
    {
        _mediador.Lectura = Ficha();
        _mediador.RespuestaEmitir = Result.Fallo<Guid>(yaEmitida ? CredencialAccesoErrores.YaEmitida : CredencialAccesoErrores.Conflicto);
        var cut = Panel();
        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        await PulsarAsync(cut, "Emitir credencial");

        var error = cut.Find("[data-pieza=error-emitir]");
        error.GetAttribute("role").Should().Be("alert");
        error.TextContent.Should().Contain("No se ha podido emitir la credencial")
            .And.Contain("Este Trabajador ya tiene una credencial vigente o alguien la ha cambiado hace un momento. Actualiza la ficha para verla.");
        cut.Find("[role=dialog] .modal-pie").TextContent.Trim().Should().Be("Actualizar la ficha");

        await PulsarAsync(cut, "Actualizar la ficha");

        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerCredencialesContratoAccesoQuery>().Should().HaveCount(2));
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task Otro_error_de_la_emision_se_enseña_en_el_dialogo_sin_cerrarlo()
    {
        _mediador.Lectura = Ficha();
        _mediador.RespuestaEmitir = Result.Fallo<Guid>(CredencialAccesoErrores.NoEncontrada);
        var cut = Panel();
        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        await PulsarAsync(cut, "Emitir credencial");

        cut.Find("[role=dialog] [role=alert]").TextContent.Should().Contain(CredencialAccesoErrores.NoEncontrada.Mensaje);
        cut.Find("[role=dialog]").TextContent.Should().Contain("Emitir credencial a Iván Sanz Lacasa");
        _mediador.Enviadas.OfType<ObtenerCredencialesContratoAccesoQuery>().Should().HaveCount(2, "como regenerar y revocar, relee la ficha");
    }

    /// <summary>
    /// Una emisión denegada (sin capacidad o fuera de la Asignación de Cartera) relee la ficha como regenerar y revocar: si la
    /// relectura dice que el actor ya no gestiona, o no se ve la ficha, la confirmación de emitir se cierra y no queda un botón
    /// «Emitir credencial» que el Command va a denegar.
    /// </summary>
    [Theory]
    [InlineData("AutorizacionInbound.SinCapacidad", false)]
    [InlineData("AutorizacionInbound.SinCapacidad", true)]
    [InlineData("CredencialAcceso.NoEncontrada", false)]
    public async Task Si_tras_una_emision_denegada_la_relectura_quita_el_permiso_la_confirmacion_se_cierra(string codigo, bool lecturaNula)
    {
        _mediador.Lectura = Ficha();
        _mediador.RespuestaEmitir = Result.Fallo<Guid>(codigo == CredencialAccesoErrores.NoEncontrada.Codigo
            ? CredencialAccesoErrores.NoEncontrada
            : CaeManager.Application.Inbound.Autorizacion.AutorizacionInboundErrores.SinCapacidad);
        _mediador.TrasComando = () => _mediador.Lectura = lecturaNula ? null : Ficha(puedeGestionar: false);
        var cut = Panel();
        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        await PulsarAsync(cut, "Emitir credencial");

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Emitir credencial");
        _mediador.Enviadas.OfType<EmitirCredencialCommand>().Should().ContainSingle();
        if (lecturaNula)
            cut.Markup.Should().Contain("No se pudieron cargar las credenciales");
        else
            cut.FindAll("[data-pieza=credenciales-sin-permiso]").Should().ContainSingle();
    }

    // ------------------------------------------------------------ Tablero 3.4: regenerar y revocar

    [Fact]
    public async Task Regenerar_avisa_de_que_la_serie_deja_de_valer_y_tras_hacerlo_lo_dice_con_las_dos_series()
    {
        _mediador.Lectura = Ficha();
        var cut = Panel();
        await FilaDe(cut, Sara).QuerySelector("button[aria-haspopup=menu]")!.ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").First(i => i.TextContent.Trim() == "Regenerar credencial").ClickAsync(new MouseEventArgs());

        var dialogo = cut.Find("[role=dialog]");
        dialogo.TextContent.Should().Contain("Acción secundaria").And.Contain("Regenerar la credencial de Sara Lahoz Pérez")
            .And.Contain("Credencial vigente · serie 1").And.Contain("La serie 1 deja de valer al instante.")
            .And.Contain("Montajes Moncayo S.L. tendrá que descargar el nuevo.").And.Contain("Pasa a la serie 2")
            .And.Contain("evidencia aceptada más reciente").And.Contain("documento corregido")
            .And.NotContain("perdido", "decisión n.º 13: un carné perdido se revoca, no se regenera");

        await PulsarAsync(cut, "Regenerar credencial");

        _mediador.Enviadas.OfType<RegenerarCredencialCommand>().Should().ContainSingle()
            .Which.Should().Be(new RegenerarCredencialCommand(CredencialSara, VersionSara), "lleva la versión que vio el diálogo");
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Mensaje.Should().Be("Credencial regenerada: serie 2. La serie 1 ya no vale.");
    }

    [Fact]
    public async Task Revocar_pide_un_motivo_cerrado_envia_el_elegido_y_ofrece_emitir_otra()
    {
        _mediador.Lectura = Ficha();
        var cut = Panel();
        await FilaDe(cut, Sara).QuerySelector("button[aria-haspopup=menu]")!.ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").First(i => i.TextContent.Trim() == "Revocar credencial").ClickAsync(new MouseEventArgs());

        cut.Find("[role=dialog]").TextContent.Should().Contain("Revocar la credencial de Sara Lahoz Pérez").And.Contain("No se puede reactivar.");
        var motivos = cut.FindAll("[data-pieza=motivos-revocacion] label");
        motivos.Select(m => m.TextContent.Trim()).Should().Equal("Pérdida o extravío", "Uso indebido", "Otro");
        cut.Find("[data-pieza=motivos-revocacion] input:checked").GetAttribute("value").Should().Be(nameof(MotivoRevocacionCredencial.PerdidaOExtravio));
        cut.FindAll("[role=dialog] textarea, [role=dialog] input[type=text]").Should().BeEmpty("«Otro» no abre un campo de texto");
        cut.Find("[role=dialog] .modal-pie .boton-destructivo").TextContent.Trim().Should().Be("Revocar credencial");

        await cut.FindAll("[data-pieza=motivos-revocacion] input")[1].ChangeAsync(new ChangeEventArgs { Value = "UsoIndebido" });
        _mediador.AlRevocar = () => _mediador.Lectura = Ficha() with
        {
            Trabajadores = [Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Revocada(1))],
        };
        await PulsarAsync(cut, "Revocar credencial");

        _mediador.Enviadas.OfType<RevocarCredencialCommand>().Should().ContainSingle()
            .Which.Should().Be(new RevocarCredencialCommand(CredencialSara, MotivoRevocacionCredencial.UsoIndebido, VersionSara));
        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
        aviso.Mensaje.Should().Be("Credencial revocada por uso indebido.");
        aviso.TextoAccion.Should().Be("Emitir credencial");

        await cut.InvokeAsync(aviso.OnAccion!);

        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Emitir credencial a Sara Lahoz Pérez").And.Contain("Nueva, serie 2"));
    }

    [Fact]
    public async Task Un_error_al_revocar_se_enseña_en_el_dialogo_y_vuelve_a_leer_la_ficha()
    {
        _mediador.Lectura = Ficha();
        _mediador.RespuestaRevocar = Result.Fallo(CredencialAccesoErrores.Conflicto);
        var cut = Panel();
        await FilaDe(cut, Sara).QuerySelector("button[aria-haspopup=menu]")!.ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").First(i => i.TextContent.Trim() == "Revocar credencial").ClickAsync(new MouseEventArgs());

        await PulsarAsync(cut, "Revocar credencial");

        cut.Find("[role=dialog] [role=alert].alerta-formulario").TextContent.Should().Contain(CredencialAccesoErrores.Conflicto.Mensaje);
        _mediador.Enviadas.OfType<ObtenerCredencialesContratoAccesoQuery>().Should().HaveCount(2);
        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty();
    }

    private async Task AbrirMenuYElegirAsync(IRenderedComponent<PanelCredencialesContrato> cut, Guid trabajador, string accion)
    {
        await FilaDe(cut, trabajador).QuerySelector("button[aria-haspopup=menu]")!.ClickAsync(new MouseEventArgs());
        await cut.FindAll("[role=menuitem]").First(i => i.TextContent.Trim() == accion).ClickAsync(new MouseEventArgs());
    }

    // ------------------------------------------------------------ Permiso perdido, operación en vuelo y textos de error

    /// <summary>
    /// Si la relectura que sigue a un fallo dice que el actor ya no gestiona (o no se ve la ficha), la confirmación de regenerar o
    /// revocar se cierra: no queda un botón que el Command va a denegar.
    /// </summary>
    [Theory]
    [InlineData("Regenerar credencial", false)]
    [InlineData("Regenerar credencial", true)]
    [InlineData("Revocar credencial", false)]
    [InlineData("Revocar credencial", true)]
    public async Task Si_tras_un_fallo_la_relectura_quita_el_permiso_la_confirmacion_se_cierra(string accion, bool lecturaNula)
    {
        _mediador.Lectura = Ficha();
        _mediador.RespuestaRegenerar = Result.Fallo<int>(CredencialAccesoErrores.Conflicto);
        _mediador.RespuestaRevocar = Result.Fallo(CredencialAccesoErrores.Conflicto);
        _mediador.TrasComando = () => _mediador.Lectura = lecturaNula ? null : Ficha(puedeGestionar: false);
        var cut = Panel();
        await AbrirMenuYElegirAsync(cut, Sara, accion);

        await PulsarAsync(cut, accion);

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        if (lecturaNula)
            cut.Markup.Should().Contain("No se pudieron cargar las credenciales");
        else
            cut.FindAll("[data-pieza=credenciales-sin-permiso]").Should().ContainSingle();
    }

    /// <summary>
    /// El aviso de revocación con «Emitir credencial» sigue a la vista; una relectura posterior que quita el permiso lo retira junto
    /// con la confirmación abierta.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_relectura_sin_permiso_para_emitir_retira_el_aviso_aunque_se_siga_gestionando(bool sigueGestionando)
    {
        var credencialElena = Guid.NewGuid();
        _mediador.Lectura = Ficha();
        _mediador.AlRevocar = () => _mediador.Lectura = Ficha() with
        {
            Trabajadores = [Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Revocada(1)),
                Fila(Elena, "Elena Marco Usón", EstadoAptitudInbound.EnTolerancia, Emitida(credencialElena, 2))],
        };
        var cut = Panel();
        await AbrirMenuYElegirAsync(cut, Sara, "Revocar credencial");
        await PulsarAsync(cut, "Revocar credencial");
        var toasts = Services.GetRequiredService<ToastService>();
        cut.WaitForAssertion(() => toasts.Mensajes.Should().ContainSingle().Which.TextoAccion.Should().Be("Emitir credencial"));

        _mediador.AlRevocar = null;
        _mediador.RespuestaRevocar = Result.Fallo(CredencialAccesoErrores.Conflicto);
        _mediador.TrasComando = () => _mediador.Lectura = new CredencialesContratoDto(sigueGestionando, Leido,
            [Fila(Sara, "Sara Lahoz Pérez", null, Revocada(1), emitir: false),
                Fila(Elena, "Elena Marco Usón", EstadoAptitudInbound.EnTolerancia, Emitida(credencialElena, 2))]);
        await AbrirMenuYElegirAsync(cut, Elena, "Revocar credencial");
        await PulsarAsync(cut, "Revocar credencial");

        cut.WaitForAssertion(() => toasts.Mensajes.Should().NotContain(m => m.TextoAccion != null, "el aviso ofrecía una emisión que ya no se puede hacer"));
        if (sigueGestionando)
        {
            cut.FindAll("[role=dialog]").Should().ContainSingle("la credencial de Elena se sigue pudiendo revocar");
            toasts.Mensajes.Should().BeEmpty("el error se ve en el diálogo");
            return;
        }

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        toasts.Mensajes.Should().ContainSingle().Which.Mensaje.Should().Be(CredencialAccesoErrores.Conflicto.Mensaje);
    }

    [Fact]
    public async Task La_confirmacion_de_emitir_se_cierra_si_solo_la_fila_pierde_la_posibilidad_de_emitir()
    {
        _mediador.Lectura = Ficha();
        _mediador.RespuestaEmitir = Result.Fallo<Guid>(CredencialAccesoErrores.NoEncontrada);
        _mediador.TrasComando = () => _mediador.Lectura = new CredencialesContratoDto(true, Leido,
            [Fila(Ivan, "Iván Sanz Lacasa", null, null, emitir: false)]);
        var cut = Panel();
        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());

        await PulsarAsync(cut, "Emitir credencial");

        cut.WaitForAssertion(() => cut.FindAll("[role=dialog]").Should().BeEmpty());
        FilaDe(cut, Ivan).QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
        aviso.Mensaje.Should().Contain(CredencialAccesoErrores.NoEncontrada.Mensaje, "el error de la emisión no puede quedar sin verse al cerrarse la confirmación");
        aviso.Tono.Should().Be(TonoToast.Error);
    }

    [Theory]
    [InlineData("es-ES", "Apto", "No apto", "Falta una credencial vigente")]
    [InlineData("ca-ES", "Apte", "No apte", "Falta una credencial vigent")]
    public void La_aptitud_de_hoy_es_la_del_Centro_y_dice_si_falta_la_credencial(
        string cultura, string apto, string noApto, string sinCredencial)
    {
        using var _ = new CulturaTemporal(cultura);
        _mediador.Lectura = Ficha();

        var cut = Panel();

        FilaDe(cut, Sara).TextContent.Should().Contain(apto).And.NotContain(sinCredencial);
        FilaDe(cut, Ivan).TextContent.Should().Contain(noApto).And.NotContain(sinCredencial);
        FilaDe(cut, Jorge).TextContent.Should().Contain(apto).And.Contain(sinCredencial);
    }

    [Theory]
    [InlineData(EstadoAptitudInbound.Apto, EstadoCredencialAcceso.Emitida, false, "Apto")]
    [InlineData(EstadoAptitudInbound.Apto, EstadoCredencialAcceso.Emitida, true, "Apto · Falta una credencial vigente")]
    [InlineData(EstadoAptitudInbound.Apto, EstadoCredencialAcceso.Caducada, false, "Apto · Falta una credencial vigente")]
    [InlineData(EstadoAptitudInbound.Apto, EstadoCredencialAcceso.Revocada, false, "Apto · Falta una credencial vigente")]
    [InlineData(EstadoAptitudInbound.Apto, null, false, "Apto · Falta una credencial vigente")]
    [InlineData(EstadoAptitudInbound.EnTolerancia, EstadoCredencialAcceso.Emitida, false, "En tolerancia")]
    [InlineData(EstadoAptitudInbound.EnTolerancia, EstadoCredencialAcceso.Emitida, true, "En tolerancia · Falta una credencial vigente")]
    [InlineData(EstadoAptitudInbound.EnTolerancia, EstadoCredencialAcceso.Caducada, false, "En tolerancia · Falta una credencial vigente")]
    [InlineData(EstadoAptitudInbound.EnTolerancia, EstadoCredencialAcceso.Revocada, false, "En tolerancia · Falta una credencial vigente")]
    [InlineData(EstadoAptitudInbound.EnTolerancia, null, false, "En tolerancia · Falta una credencial vigente")]
    [InlineData(EstadoAptitudInbound.NoApto, EstadoCredencialAcceso.Emitida, false, "No apto")]
    [InlineData(EstadoAptitudInbound.NoApto, EstadoCredencialAcceso.Emitida, true, "No apto")]
    [InlineData(EstadoAptitudInbound.NoApto, EstadoCredencialAcceso.Caducada, false, "No apto")]
    [InlineData(EstadoAptitudInbound.NoApto, EstadoCredencialAcceso.Revocada, false, "No apto")]
    [InlineData(EstadoAptitudInbound.NoApto, null, false, "No apto")]
    public void El_acceso_de_hoy_cruza_el_cumplimiento_con_la_credencial(
        EstadoAptitudInbound aptitud, EstadoCredencialAcceso? credencial, bool requiereReemision, string esperado)
    {
        var resumen = credencial is { } estado ? Emitida(CredencialSara, 1) with { Estado = estado } : null;
        _mediador.Lectura = new CredencialesContratoDto(true, Leido,
            [Fila(Sara, "Sara Lahoz Pérez", aptitud, resumen) with { RequiereReemision = requiereReemision }]);

        var celda = FilaDe(Panel(), Sara).QuerySelectorAll("td")[1];
        string.Join(" ", celda.ChildNodes.Select(n => n.NodeName == "BR" ? "·" : n.TextContent.Trim()).Where(x => x.Length > 0)).Should().Be(esperado);
    }

    [Fact]
    public void La_revocacion_no_oculta_que_falta_una_evidencia_aceptada_para_volver_a_emitir()
    {
        _mediador.Lectura = new CredencialesContratoDto(true, Leido,
            [Fila(Jorge, "Jorge Ibáñez Royo", null, Revocada(2), validado: false)]);

        var fila = FilaDe(Panel(), Jorge);
        fila.TextContent.Should().Contain("pérdida o extravío").And.Contain("un documento validado del Trabajador");
        fila.QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
    }

    [Fact]
    public void Emitir_depende_de_la_consulta_y_no_del_documento_validado_en_este_contrato()
    {
        _mediador.Lectura = new CredencialesContratoDto(true, Leido,
        [
            Fila(Ivan, "Iván Sanz Lacasa", null, null, validado: true, emitir: false),
            Fila(Marina, "Marina Español Cabrera", null, null, validado: false, emitir: true),
        ]);

        var cut = Panel();

        FilaDe(cut, Ivan).TextContent.Should().Contain("la asignación del Trabajador esté confirmada");
        FilaDe(cut, Ivan).QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        FilaDe(cut, Marina).QuerySelector("button")!.HasAttribute("disabled").Should().BeFalse(
            "la fila sigue la decisión de la consulta, no el documento validado");
    }

    [Fact]
    public async Task El_documento_anterior_impide_emitir_y_regenerar_pero_no_revocar()
    {
        _mediador.Lectura = new CredencialesContratoDto(true, Leido,
        [
            Fila(Ivan, "Iván Sanz", null, null, emitir: false) with { FaltaValidarDocumento = true },
            Fila(Sara, "Sara Lahoz", EstadoAptitudInbound.NoApto, Emitida(CredencialSara, 1), regenerar: false)
                with { RequiereReemision = true, FaltaValidarDocumento = true },
            Fila(Jorge, "Jorge Ibáñez", EstadoAptitudInbound.NoApto, Emitida(Guid.NewGuid(), 1), regenerar: false)
                with { RequiereReemision = true },
        ]);

        var cut = Panel();
        FilaDe(cut, Ivan).TextContent.Should().Contain("validar una evidencia").And.NotContain("asignación");
        FilaDe(cut, Ivan).QuerySelector("button")!.HasAttribute("disabled").Should().BeTrue();
        const string aviso = "La credencial de acceso ya no permite entrar. Revócala o regenérala.";
        // Sin ficha vigente se muestra el mismo aviso, sin pedir una validación que no permitiría regenerar.
        FilaDe(cut, Jorge).TextContent.Should().Contain(aviso).And.NotContain("documento").And.NotContain("baja");
        FilaDe(cut, Sara).TextContent.Should().Contain(aviso).And.Contain("documento de identidad actual del Trabajador");

        foreach (var trabajador in new[] { Sara, Jorge })
        {
            var boton = FilaDe(cut, trabajador).QuerySelector("button[aria-haspopup=menu]")!;
            await boton.ClickAsync(new MouseEventArgs());
            var acciones = cut.FindAll("[role=menuitem]");
            acciones.Single(i => i.TextContent.Contains("Regenerar")).HasAttribute("disabled").Should().BeTrue();
            acciones.Single(i => i.TextContent.Contains("Revocar")).HasAttribute("disabled").Should().BeFalse();
            await boton.ClickAsync(new MouseEventArgs());
        }
    }

    [Theory]
    [InlineData("Emitir credencial", false)]
    [InlineData("Emitir credencial", true)]
    [InlineData("Regenerar credencial", false)]
    [InlineData("Regenerar credencial", true)]
    [InlineData("Revocar credencial", false)]
    [InlineData("Revocar credencial", true)]
    public async Task El_aviso_de_otra_ficha_identifica_el_contrato_y_no_ofrece_emitir(string accion, bool falla)
    {
        _mediador.Lectura = Ficha();
        if (falla)
        {
            _mediador.RespuestaEmitir = Result.Fallo<Guid>(CredencialAccesoErrores.NoEncontrada);
            _mediador.RespuestaRegenerar = Result.Fallo<int>(CredencialAccesoErrores.NoEncontrada);
            _mediador.RespuestaRevocar = Result.Fallo(CredencialAccesoErrores.Conflicto);
        }
        _mediador.AlRevocar = () => _mediador.Lectura = new CredencialesContratoDto(true, Leido,
            [Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Revocada(1))]);
        var otraFicha = false;
        _mediador.TrasComando = () =>
        {
            otraFicha = true;
            // La relectura cierra la confirmación de emitir y el error ya se muestra en un aviso.
            if (falla && accion == "Emitir credencial")
                _mediador.Lectura = Ficha(puedeGestionar: false);
        };
        var cut = Panel();
        cut.Render(p => p.Add(c => c.AvisoDeOtraFicha, mensaje => otraFicha ? $"Contrato con Montajes — {mensaje}" : null));
        if (accion == "Emitir credencial")
            await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());
        else
            await AbrirMenuYElegirAsync(cut, Sara, accion);

        await PulsarAsync(cut, accion);

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which;
        aviso.Mensaje.Should().StartWith("Contrato con Montajes — ");
        if (falla && accion != "Revocar credencial")
            aviso.Mensaje.Should().EndWith(CredencialAccesoErrores.NoEncontrada.Mensaje);
        aviso.Tono.Should().Be(falla ? TonoToast.Error : TonoToast.Exito);
        aviso.TextoAccion.Should().BeNull();
        aviso.OnAccion.Should().BeNull();
    }

    [Fact]
    public async Task Desmontar_el_panel_retira_el_aviso_de_revocacion_que_ofrecia_emitir()
    {
        _mediador.Lectura = Ficha();
        _mediador.AlRevocar = () => _mediador.Lectura = new CredencialesContratoDto(true, Leido,
            [Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Revocada(1))]);
        var cut = Panel();
        await AbrirMenuYElegirAsync(cut, Sara, "Revocar credencial");
        await PulsarAsync(cut, "Revocar credencial");
        var toasts = Services.GetRequiredService<ToastService>();
        toasts.Mensajes.Should().ContainSingle().Which.TextoAccion.Should().Be("Emitir credencial");

        await DisposeComponentsAsync();

        toasts.Mensajes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_revocacion_que_termina_tras_desmontar_el_panel_avisa_sin_ofrecer_emitir(bool otraFicha)
    {
        _mediador.Lectura = Ficha();
        var iniciada = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.PuertaRevocar = puerta;
        _mediador.AlRevocar = () =>
        {
            _mediador.Lectura = new CredencialesContratoDto(true, Leido,
                [Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Revocada(1))]);
            iniciada.SetResult();
        };
        var cut = Panel();
        cut.Render(p => p.Add(c => c.AvisoDeOtraFicha, mensaje => otraFicha ? $"Contrato con Montajes — {mensaje}" : null));
        await AbrirMenuYElegirAsync(cut, Sara, "Revocar credencial");
        var revocacion = PulsarAsync(cut, "Revocar credencial");
        await iniciada.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // «iniciada» se completa desde el despachador, que puede seguir ocupado: ver CierreDePagina.
        await CierreDePagina.CerrarPaginaAsync(cut, this);
        puerta.SetResult();
        await revocacion;

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Which;
        var prefijo = otraFicha ? "Contrato con Montajes — " : "";
        aviso.Mensaje.Should().Be($"{prefijo}Credencial revocada por pérdida o extravío.");
        aviso.Tono.Should().Be(TonoToast.Exito);
        aviso.TextoAccion.Should().BeNull();
        aviso.OnAccion.Should().BeNull();
    }

    /// <summary>Si la relectura que sigue a la revocación no deja emitir a ese Trabajador, el aviso no ofrece «Emitir credencial».</summary>
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task Si_no_se_puede_emitir_el_aviso_de_revocacion_no_lo_ofrece(bool puedeGestionar, bool documentoValidado, bool puedeEmitir)
    {
        _mediador.Lectura = Ficha();
        _mediador.AlRevocar = () => _mediador.Lectura = new CredencialesContratoDto(puedeGestionar, Leido,
            [Fila(Sara, "Sara Lahoz Pérez", null, Revocada(1), documentoValidado, emitir: puedeEmitir)]);
        var cut = Panel();
        await AbrirMenuYElegirAsync(cut, Sara, "Revocar credencial");

        await PulsarAsync(cut, "Revocar credencial");

        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
        aviso.Mensaje.Should().Be("Credencial revocada por pérdida o extravío.");
        aviso.TextoAccion.Should().BeNull();
        aviso.OnAccion.Should().BeNull();
    }

    /// <summary>
    /// Con una emisión en vuelo, la acción del aviso de revocación de otro Trabajador no cambia el Trabajador del diálogo, y el
    /// diálogo de éxito habla del Trabajador emitido.
    /// </summary>
    [Fact]
    public async Task Con_una_emision_en_vuelo_el_aviso_de_revocacion_no_cambia_el_Trabajador()
    {
        _mediador.Lectura = Ficha();
        _mediador.AlRevocar = () => _mediador.Lectura = Ficha() with
        {
            Trabajadores = [Fila(Ivan, "Iván Sanz Lacasa", EstadoAptitudInbound.NoApto, null),
                Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Revocada(1))],
        };
        var cut = Panel();
        await AbrirMenuYElegirAsync(cut, Sara, "Revocar credencial");
        await PulsarAsync(cut, "Revocar credencial");
        var aviso = Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle().Subject;
        aviso.TextoAccion.Should().Be("Emitir credencial");

        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());
        var puerta = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.PuertaEmitir = puerta;
        _mediador.AlEmitir = () => _mediador.Lectura = Ficha() with
        {
            Trabajadores = [Fila(Ivan, "Iván Sanz Lacasa", EstadoAptitudInbound.NoApto, Emitida(_mediador.RespuestaEmitir.Valor, 1)),
                Fila(Sara, "Sara Lahoz Pérez", EstadoAptitudInbound.Apto, Revocada(1))],
        };
        var emision = PulsarAsync(cut, "Emitir credencial");
        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<EmitirCredencialCommand>().Should().ContainSingle());

        await cut.InvokeAsync(aviso.OnAccion!);

        cut.Find("[role=dialog]").TextContent.Should().Contain("Emitir credencial a Iván Sanz Lacasa").And.NotContain("Sara");
        puerta.SetResult();
        await emision;
        cut.WaitForAssertion(() => cut.Find("[data-pieza=credencial-emitida]").TextContent.Should().Contain("Iván Sanz Lacasa").And.NotContain("Sara"));
    }

    [Theory]
    [InlineData("vigente")]
    [InlineData("revocada")]
    [InlineData("regenerada")]
    [InlineData("sin-fila")]
    [InlineData("sin-lectura")]
    public async Task El_aviso_de_emision_solo_cuenta_lo_confirmado_y_una_lectura_posterior_no_lo_cambia(string relectura)
    {
        _mediador.Lectura = Ficha();
        var propia = Emitida(_mediador.RespuestaEmitir.Valor, 1);
        IReadOnlyList<TrabajadorCredencialDto> Con(CredencialResumenDto credencial) => [Fila(Ivan, "Iván Sanz Lacasa", EstadoAptitudInbound.Apto, credencial)];
        _mediador.AlEmitir = () => _mediador.Lectura = new CredencialesContratoDto(true, Leido, Con(propia));
        var cut = Panel();
        await FilaDe(cut, Ivan).QuerySelector("button")!.ClickAsync(new MouseEventArgs());
        await PulsarAsync(cut, "Emitir credencial");
        cut.WaitForAssertion(() => cut.Find("[data-pieza=credencial-emitida]"));
        var antes = cut.Find("[role=dialog]").TextContent;
        antes.Should().Contain("Se ha emitido la credencial de acceso. Consulta su estado en el contrato.")
            .And.Contain("Iván Sanz Lacasa").And.NotContainAny("descarg", "serie", "Serie", "vigente");

        _mediador.Lectura = relectura == "sin-lectura" ? null : new CredencialesContratoDto(true, Leido, relectura switch
        {
            "vigente" => Con(propia),
            "revocada" => Con(propia with { Estado = EstadoCredencialAcceso.Revocada }),
            "regenerada" => Con(propia with { Serie = 2 }),
            _ => [],
        });
        var lecturas = _mediador.Enviadas.OfType<ObtenerCredencialesContratoAccesoQuery>().Count();
        cut.Render(p => p.Add(c => c.Revision, 1));

        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerCredencialesContratoAccesoQuery>().Count().Should().BeGreaterThan(lecturas));
        cut.WaitForState(() => !cut.Markup.Contains("esqueleto-lista"), TimeSpan.FromSeconds(5));
        cut.Find("[role=dialog]").TextContent.Should().Be(antes);
    }

    /// <summary>
    /// Los fallos de los Commands se enseñan con su texto de los recursos, no con el de Application: el castellano coincide con el
    /// mensaje de Application y un código sin texto propio cae al genérico.
    /// </summary>
    [Theory]
    [InlineData("CredencialAcceso.NoEncontrada", "No encontramos al Trabajador o su credencial de acceso.")]
    [InlineData("CredencialAcceso.EstadoNoAdmite", "La credencial no está en un estado que admita este cambio.")]
    [InlineData("CredencialAcceso.Conflicto", "La credencial cambió mientras la modificabas. Vuelve a abrirla e inténtalo de nuevo.")]
    [InlineData("AutorizacionInbound.SinCapacidad", "No tienes permiso para esta acción de Valida en esta organización.")]
    [InlineData("Validacion.Desconocida", "No se pudo completar la acción. Inténtalo de nuevo.")]
    public async Task Un_error_al_revocar_se_enseña_con_el_texto_de_los_recursos(string codigo, string texto)
    {
        _mediador.Lectura = Ficha();
        _mediador.RespuestaRevocar = Result.Fallo(Error.Crear(codigo, "mensaje de Application que no se enseña"));
        var cut = Panel();
        await AbrirMenuYElegirAsync(cut, Sara, "Revocar credencial");

        await PulsarAsync(cut, "Revocar credencial");

        cut.Find("[role=dialog] [role=alert].alerta-formulario").TextContent.Trim().Should().Be(texto);
    }

    [Fact]
    public void Los_textos_de_error_en_castellano_son_los_mensajes_de_Application()
    {
        var textos = Services.GetRequiredService<Microsoft.Extensions.Localization.IStringLocalizer<
            CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos.TextosContratosAcceso>>();
        var cultura = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("es-ES");
            textos["CredErrorNoEncontrada"].Value.Should().Be(CredencialAccesoErrores.NoEncontrada.Mensaje);
            textos["CredErrorEstadoNoAdmite"].Value.Should().Be(CredencialAccesoErrores.EstadoNoAdmite.Mensaje);
            textos["CredErrorConflicto"].Value.Should().Be(CredencialAccesoErrores.Conflicto.Mensaje);
            textos["CredErrorSinPermiso"].Value.Should().Be(
                CaeManager.Application.Inbound.Autorizacion.AutorizacionInboundErrores.SinCapacidad.Mensaje);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = cultura;
        }
    }

    [Theory]
    [InlineData(true, "Primer cal validar una evidència amb el document d’identitat actual del Treballador.")]
    [InlineData(false, "La credencial ha canviat mentre la modificaves. Torna-la a obrir i torna-ho a provar.")]
    public async Task Bajo_ca_ES_el_error_al_regenerar_sale_en_catalan(bool faltaValidar, string mensaje)
    {
        var cultura = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("ca-ES");
            _mediador.Lectura = Ficha();
            var error = faltaValidar ? CredencialAccesoErrores.FaltaValidarDocumento : CredencialAccesoErrores.Conflicto;
            _mediador.RespuestaRegenerar = Result.Fallo<int>(error);
            var cut = Panel();
            await AbrirMenuYElegirAsync(cut, Sara, "Regenera la credencial");

            await PulsarAsync(cut, "Regenera la credencial");

            cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain(mensaje).And.NotContain(error.Mensaje));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = cultura;
        }
    }

    private sealed class MediadorDePrueba : IMediator
    {
        public CredencialesContratoDto? Lectura { get; set; }
        public Result<Guid> RespuestaEmitir { get; set; } = Result.Exito(Guid.NewGuid());
        public Result<int> RespuestaRegenerar { get; set; } = Result.Exito(2);
        public Result RespuestaRevocar { get; set; } = Result.Exito();
        public Action? AlEmitir { get; set; }
        public Action? AlRevocar { get; set; }

        /// <summary>Tras cualquier comando, con éxito o sin él: la lectura que verá la relectura siguiente.</summary>
        public Action? TrasComando { get; set; }

        /// <summary>Retiene la emisión hasta que el test la suelta: deja una operación en vuelo.</summary>
        public TaskCompletionSource? PuertaEmitir { get; set; }
        public TaskCompletionSource? PuertaRevocar { get; set; }

        /// <summary>Retiene cada petición, lectura u orden, hasta que termina la tarea que devuelve.</summary>
        public Func<object, Task>? Espera { get; set; }

        public ListaSegura<object> Enviadas { get; } = [];

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            // Se anota antes de ceder el hilo: cut.WaitForAssertion solo vuelve a mirar con un repintado y, si la petición queda
            // retenida, el de «en vuelo» es el último. Anotada después, la espera podía mirar antes y no volver a hacerlo.
            Enviadas.Add(request);
            await Task.Yield();
            if (Espera is { } espera)
                await espera(request);
            if (request is EmitirCredencialCommand && PuertaEmitir is { } puerta)
                await puerta.Task;
            object respuesta = request switch
            {
                ObtenerCredencialesContratoAccesoQuery => Lectura!,
                EmitirCredencialCommand => Emitir(),
                RegenerarCredencialCommand => RespuestaRegenerar,
                RevocarCredencialCommand => Revocar(),
                _ => throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}."),
            };
            if (request is RevocarCredencialCommand && PuertaRevocar is { } revocacion)
                await revocacion.Task;
            if (request is not ObtenerCredencialesContratoAccesoQuery)
                TrasComando?.Invoke();
            return (TResponse)respuesta;
        }

        private Result<Guid> Emitir()
        {
            if (RespuestaEmitir.EsExitoso)
                AlEmitir?.Invoke();
            return RespuestaEmitir;
        }

        private Result Revocar()
        {
            if (RespuestaRevocar.EsExitoso)
                AlRevocar?.Invoke();
            return RespuestaRevocar;
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            Task.CompletedTask;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
