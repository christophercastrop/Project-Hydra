using Bunit;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Inbound.ConsentimientoLectura.Queries.ObtenerQuienLee;
using CaeManager.Domain.Documentos;
using CaeManager.Web.Features.Inbound.TenantTec;
using CaeManager.Web.Features.Inbound.TenantTec.Components;
using CaeManager.Web.Features.Inbound.TenantTec.Pages;
using CaeManager.Web.Features.Inbound.TenantTec.Recursos;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Xunit;

namespace CaeManager.Web.Tests;

internal static class LecturaParaEntregaTec
{
    public static QuienLeeDto Panorama(Guid contratoId, EstadoLecturaTenantTce estado, bool enVigor = true)
    {
        var fecha = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var revocada = estado == EstadoLecturaTenantTce.RevocadaPorTi;
        return new QuienLeeDto(
            estado == EstadoLecturaTenantTce.SinConsentimiento ? null : new ConsentimientoVigenteDto(Guid.NewGuid(), fecha, "v1", null),
            [new TenantTceQuienLeeDto(Guid.NewGuid(), null, revocada ? fecha : null, EstadoConfirmacionPar.Confirmado, 0, null,
                [new ContratoQuienLeeDto(contratoId, Guid.NewGuid(), null, "Activo", DateOnly.FromDateTime(fecha), null, enVigor)], estado)],
            TieneCuentaPropiaAdministradora: true);
    }
}

/// <summary>
/// El adaptador de Requerimientos del Tenant TEC (demo Inbound, P1): traduce lo que calcula
/// <see cref="ObtenerRequerimientosTecQuery"/> a las filas de la pantalla: «Pendiente de subir» sin documento vigente propio y,
/// con documento, el veredicto del Tenant TCE o, si falta, «Pendiente de validar» con lectura vigente y «Guardado» en otro caso. El rechazo
/// aparece también en el historial del formulario de subida. Datos ficticios.
/// </summary>
public sealed class RequerimientosTenantTecConBackendTests : BunitContext
{
    private static readonly Guid ContratoId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    public RequerimientosTenantTecConBackendTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddLogging();
        // El aviso de contrato nuevo ya no lo monta Requerimientos sino el Inicio (ComponenteDeInicio); el sustituto sin backend queda registrado por si una prueba lo resuelve.
        Services.AddScoped<IAvisoContratoTenantTec, AvisoContratoTenantTecSinBackend>();
    }

    private sealed class MediadorDePrueba(IReadOnlyList<RequerimientoTecDto> filas, Exception? fallo = null) : IMediator
    {
        public int Consultas { get; private set; }
        public int ConsultasLectura { get; private set; }
        public bool SoloEntrega { get; private set; }
        public bool AvisaSinPermiso { get; private set; }
        public QuienLeeDto? Panorama { get; set; } = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.Lee);
        public bool FallaLectura { get; init; }
        public List<ObtenerHistorialDocumentalTecQuery> ConsultasHistorial { get; } = [];
        public IReadOnlyList<VersionDocumentalTecDto>? Versiones { get; set; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (request is ObtenerHistorialDocumentalTecQuery historial)
            {
                ConsultasHistorial.Add(historial);
                return Versiones is { } versiones
                    ? (TResponse)(object)versiones
                    : throw new InvalidOperationException("Fallo de lectura del historial");
            }
            if (request is ObtenerQuienLeeQuery lectura)
            {
                SoloEntrega = lectura.SoloEntrega;
                ConsultasLectura++;
                return FallaLectura ? throw new InvalidOperationException("Fallo de lectura") : (TResponse)(object)Panorama!;
            }
            Consultas++;
            AvisaSinPermiso = request is ObtenerRequerimientosTecQuery { AvisarSinPermiso: true };
            return request is ObtenerRequerimientosTecQuery { ConVeredictos: true }
                ? fallo is null ? (TResponse)(object)filas : throw fallo
                : throw new NotSupportedException($"Petición no prevista en este test: {request.GetType().Name}.");
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => Task.CompletedTask;
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => Task.FromResult<object?>(null);
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification => Task.CompletedTask;
    }

    internal static RequerimientoTecDto Fila(
        string tipo, SujetoRequerimientoTec sujeto, string sujetoNombre, bool conDocumento,
        string cliente = "Logística Delta Sur S.A.", EstadoDocumento? estadoDocumento = null, DateOnly? vence = null,
        string capa = "DeCentro", string[]? capas = null, VeredictoRequerimientoTecDto? veredicto = null) =>
        new(Guid.NewGuid(), ContratoId, Guid.NewGuid(), sujeto, Guid.NewGuid(), "Logística Delta Sur", cliente, "Planta Zaragoza Norte",
            tipo, "Certificado vigente",
            (capas ?? [capa]).Select(c => new NivelRequerimientoTecDto(Guid.NewGuid(), c, "GeneralTec")).ToList(),
            true, "Montajes Moncayo S.L.", sujetoNombre,
            conDocumento ? EstadoRequerimientoTecSinVeredicto.PendienteDeValidar : EstadoRequerimientoTecSinVeredicto.PendienteDeSubir,
            conDocumento ? estadoDocumento ?? EstadoDocumento.Vigente : null, vence, conDocumento ? 1 : 0, false,
            Veredicto: veredicto)
        {
            AdmiteSubida = true,
        };

    private static readonly DateTime FechaVeredicto = new(2026, 11, 10, 9, 30, 0, DateTimeKind.Utc);
    private static readonly Guid DocumentoOrigenId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");

    private static VeredictoRequerimientoTecDto Aceptado() => new(EstadoVeredictoTec.Aceptada, null, FechaVeredicto, DocumentoOrigenId);

    private static VeredictoRequerimientoTecDto RechazadoPor(string? motivo) => new(EstadoVeredictoTec.Rechazada, motivo, FechaVeredicto, DocumentoOrigenId);

    private RequerimientosTenantTecConBackend Adaptador(MediadorDePrueba mediador) =>
        new(mediador, Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>());

    [Theory]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, true, false, EstadoEntregaTec.SinEntrega)]
    [InlineData(EstadoLecturaTenantTce.RevocadaPorTi, true, false, EstadoEntregaTec.SinEntrega)]
    [InlineData(EstadoLecturaTenantTce.Lee, true, false, EstadoEntregaTec.LecturaVigente)]
    [InlineData(EstadoLecturaTenantTce.Lee, false, false, EstadoEntregaTec.SinEntrega)]
    [InlineData(null, true, true, EstadoEntregaTec.NoDisponible)]
    public async Task La_lectura_informa_sin_impedir_la_subida_ni_alterar_veredictos(
        EstadoLecturaTenantTce? lectura, bool enVigor, bool falla, EstadoEntregaTec entrega)
    {
        var fila = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento: true);
        var mediador = new MediadorDePrueba([
            Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", conDocumento: false),
            fila,
            fila with { Id = Guid.NewGuid(), Veredicto = Aceptado() },
        ])
        {
            Panorama = lectura is { } estado ? LecturaParaEntregaTec.Panorama(ContratoId, estado, enVigor) : null,
            FallaLectura = falla,
        };

        var filas = await Adaptador(mediador).ListarAsync();

        mediador.ConsultasLectura.Should().Be(1);
        mediador.SoloEntrega.Should().BeFalse();
        mediador.AvisaSinPermiso.Should().BeTrue();
        filas.Should().OnlyContain(f => f.Entrega == entrega);
        filas[0].Accion.Should().Be(AccionRequerimientoTec.Subir);
        filas[1].Estado.Should().Be(entrega == EstadoEntregaTec.LecturaVigente
            ? EstadoRequerimientoTec.PendienteDeValidar : EstadoRequerimientoTec.Guardado);
        filas[1].Accion.Should().Be(AccionRequerimientoTec.Ninguna);
        filas[2].Estado.Should().Be(EstadoRequerimientoTec.Validado);
    }

    [Fact]
    public async Task Un_consentimiento_sin_eleccion_no_anuncia_la_entrega_de_Empresa()
    {
        var empresa = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", conDocumento: true)
            with
        { EmpresaSinEleccion = true };
        var persona = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento: true);
        var filas = await Adaptador(new MediadorDePrueba([empresa, persona])).ListarAsync();
        filas[0].Entrega.Should().Be(EstadoEntregaTec.SinEntrega);
        filas[0].Estado.Should().Be(EstadoRequerimientoTec.Guardado);
        filas[1].Estado.Should().Be(EstadoRequerimientoTec.PendienteDeValidar);
    }

    [Fact]
    public async Task Sin_la_asignacion_confirmada_el_documento_queda_Guardado_aunque_el_contrato_se_lea()
    {
        var pendiente = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento: true)
            with
        { AsignacionSinConfirmar = true, PendienteDeValidacion = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()) };
        var confirmada = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Luis", conDocumento: true);

        var filas = await Adaptador(new MediadorDePrueba([pendiente, confirmada])).ListarAsync();

        filas[0].Estado.Should().Be(EstadoRequerimientoTec.Guardado);
        filas[0].Entrega.Should().Be(EstadoEntregaTec.AsignacionSinConfirmar);
        PresentacionTenantTec.AvisoEntrega(Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>(), filas[0].Entrega)
            .Should().Contain("confirme su asignación");
        filas[0].Accion.Should().Be(AccionRequerimientoTec.SubirOtro, "quien se equivoca de archivo puede sustituirlo mientras tanto");
        filas[1].Estado.Should().Be(EstadoRequerimientoTec.PendienteDeValidar);

        var sinEntrega = await Adaptador(new MediadorDePrueba([pendiente])
        {
            Panorama = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.RevocadaPorTi),
        }).ListarAsync();
        sinEntrega[0].Entrega.Should().Be(EstadoEntregaTec.SinEntrega, "sin lectura del contrato ese es el motivo que manda");
    }

    [Theory]
    [InlineData("es-ES", "Los documentos de este Trabajador se guardan en tu organización. Mientras el Cliente no confirme su asignación, no puede leer los originales a través de este contrato. Lo que ya validó se conserva como prueba.")]
    [InlineData("ca-ES", "Els documents d\u0027aquest Treballador es desen a la teva organització. Mentre el Client no confirmi la seva assignació, no en pot llegir els originals a través d\u0027aquest contracte. El que ja va validar es conserva com a prova.")]
    public void Sin_la_asignacion_confirmada_el_formulario_dice_que_no_se_lee_y_que_uno_nuevo_sustituye_al_guardado(string cultura, string aviso)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var dto = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento: true) with
            {
                AsignacionSinConfirmar = true,
                PendienteDeValidacion = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()),
            };

            var cut = PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: true);

            cut.Find("[role=dialog] p[data-aviso-sustituye-pendiente]").TextContent.Should().Be(
                Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>()["SbSustituyePendiente"].Value);
            cut.Find("[role=dialog]").TextContent.Should().Contain(aviso);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Con_un_contrato_confirmado_y_otro_no_el_aviso_solo_habla_del_que_no_lo_esta()
    {
        var otroContrato = Guid.NewGuid();
        var original = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid());
        var sinConfirmar = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento: true) with
        {
            AsignacionSinConfirmar = true,
            PendienteDeValidacion = original,
        };
        var confirmado = sinConfirmar with { Id = Guid.NewGuid(), ContratoAccesoId = otroContrato, AsignacionSinConfirmar = false };
        var lectura = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.Lee);

        var filas = await Adaptador(new MediadorDePrueba([sinConfirmar, confirmado])
        {
            Panorama = lectura with
            {
                TenantsTce = [.. lectura.TenantsTce, .. LecturaParaEntregaTec.Panorama(otroContrato, EstadoLecturaTenantTce.Lee).TenantsTce],
            },
        }).ListarAsync();

        var textos = Services.GetRequiredService<IStringLocalizer<TextosInboundTenantTec>>();
        PresentacionTenantTec.AvisoEntrega(textos, filas[0].Entrega).Should().Contain("no puede leer los originales a través de este contrato.");
        filas[1].Entrega.Should().Be(EstadoEntregaTec.LecturaVigente);
        PresentacionTenantTec.AvisoEntrega(textos, filas[1].Entrega).Should().BeNull();
    }

    [Fact]
    public async Task La_revocacion_de_un_destinatario_no_afecta_al_otro_con_el_mismo_nombre()
    {
        var otro = Guid.NewGuid();
        var vigente = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.Lee);
        var revocado = LecturaParaEntregaTec.Panorama(otro, EstadoLecturaTenantTce.RevocadaPorTi);
        var fila = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", conDocumento: true);
        var mediador = new MediadorDePrueba([
            fila,
            fila with { Id = Guid.NewGuid(), ContratoAccesoId = otro },
            fila with { Id = Guid.NewGuid(), ContratoAccesoId = Guid.NewGuid() },
        ])
        {
            Panorama = vigente with { TenantsTce = [.. vigente.TenantsTce, .. revocado.TenantsTce] },
        };

        var filas = await Adaptador(mediador).ListarAsync();

        filas.Select(f => f.Entrega).Should().Equal(EstadoEntregaTec.LecturaVigente, EstadoEntregaTec.SinEntrega, EstadoEntregaTec.NoDisponible);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_el_documento_Aceptado_es_Validado_con_la_vigencia_de_la_evidencia_y_solo_se_sustituye_un_original_vigente(bool documentoVigente)
    {
        var vence = new DateOnly(2027, 3, 4);
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            estadoDocumento: EstadoDocumento.Vigente, vence: vence, veredicto: Aceptado()) with
        {
            Estado = documentoVigente ? EstadoRequerimientoTecSinVeredicto.PendienteDeValidar : EstadoRequerimientoTecSinVeredicto.PendienteDeSubir,
            DocumentosVigentes = documentoVigente ? 1 : 0,
        };

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.Validado);
        r.Vigencia.Should().Be(VigenciaRequerimientoTec.Vigente);
        r.Hasta.Should().Be(vence);
        r.Accion.Should().Be(documentoVigente ? AccionRequerimientoTec.Subir : AccionRequerimientoTec.Ninguna);
        r.Sustituta.Should().BeNull();
        r.HayDocumento.Should().BeTrue();
        r.Motivo.Should().BeNull();
    }

    [Theory]
    [InlineData(EstadoDocumento.Vencido, VigenciaRequerimientoTec.Vencido)]
    [InlineData(EstadoDocumento.SinConfirmar, VigenciaRequerimientoTec.SinVigencia)]
    public async Task Un_Validado_sin_vigencia_permite_subir_otro_documento(EstadoDocumento estado, VigenciaRequerimientoTec vigencia)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            estadoDocumento: estado, veredicto: Aceptado());

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.Validado);
        r.Vigencia.Should().Be(vigencia);
        r.Accion.Should().Be(AccionRequerimientoTec.Subir);
    }

    private static RequerimientoTecDto ConSustitutaPendiente(EstadoDocumento estado = EstadoDocumento.Vigente) =>
        Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            estadoDocumento: estado, vence: new DateOnly(2027, 3, 4), veredicto: Aceptado()) with
        {
            PendienteDeValidacion = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()),
        };

    [Theory]
    [InlineData(EstadoLecturaTenantTce.Lee, EstadoRequerimientoTec.PendienteDeValidar)]
    [InlineData(EstadoLecturaTenantTce.RevocadaPorTi, EstadoRequerimientoTec.Guardado)]
    public async Task Con_una_sustituta_a_la_espera_el_requerimiento_sigue_Validado_con_su_vigencia(
        EstadoLecturaTenantTce lectura, EstadoRequerimientoTec estadoSustituta)
    {
        var mediador = new MediadorDePrueba([ConSustitutaPendiente()]) { Panorama = LecturaParaEntregaTec.Panorama(ContratoId, lectura) };

        var r = (await Adaptador(mediador).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.Validado);
        r.Vigencia.Should().Be(VigenciaRequerimientoTec.Vigente);
        r.Hasta.Should().Be(new DateOnly(2027, 3, 4));
        r.Sustituta.Should().Be(new SustitutaTec(estadoSustituta));
        r.Accion.Should().Be(AccionRequerimientoTec.Ninguna, "ya hay una versión nueva a la espera");
    }

    [Fact]
    public async Task Si_el_Validado_ha_vencido_se_puede_subir_aunque_haya_una_sustituta_a_la_espera()
    {
        var r = (await Adaptador(new MediadorDePrueba([ConSustitutaPendiente(EstadoDocumento.Vencido)])).ListarAsync()).Single();

        r.Sustituta!.Estado.Should().Be(EstadoRequerimientoTec.PendienteDeValidar);
        r.Accion.Should().Be(AccionRequerimientoTec.Subir);
    }

    [Theory]
    [InlineData(false, true, EstadoRequerimientoTec.Rechazado, AccionRequerimientoTec.Subir)]
    [InlineData(true, true, EstadoRequerimientoTec.Incompleto, AccionRequerimientoTec.Subir)]
    [InlineData(false, false, EstadoRequerimientoTec.Rechazado, AccionRequerimientoTec.Ninguna)]
    public async Task Una_sustituta_rechazada_no_retira_el_Validado_y_se_corrige_si_admite_subida(
        bool incompleto, bool admiteSubida, EstadoRequerimientoTec estadoSustituta, AccionRequerimientoTec accion)
    {
        const string motivo = "Falta la firma.";
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true, veredicto: Aceptado()) with
        {
            AdmiteSubida = admiteSubida,
            RechazoSustituta = RechazadoPor(motivo) with { DocumentoOrigenId = Guid.NewGuid(), EsIncompleto = incompleto },
        };

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.Validado);
        r.Motivo.Should().BeNull("el motivo es de la versión nueva, no del documento validado");
        r.Sustituta.Should().Be(new SustitutaTec(estadoSustituta, FechaVeredicto, motivo));
        r.Accion.Should().Be(accion);
    }

    [Fact]
    public void La_lista_y_el_detalle_avisan_de_que_el_anterior_sigue_vigente_con_una_sustituta_a_la_espera()
    {
        var dto = ConSustitutaPendiente();
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos();

        cut.WaitForAssertion(() => cut.Find("tbody [data-sustituta]").TextContent.Should().Be("Estado del otro documento · Pendiente de validar"));
        cut.Find("tbody tr").TextContent.Should().Contain("Validado").And.Contain("Vigente");
        cut.Find("tbody .req-nombre").Click();
        cut.WaitForAssertion(() => cut.Find("[role=dialog] [data-sustituta]").TextContent.Should().Contain("Estado del otro documento · Pendiente de validar")
            .And.Contain("Mientras Logística Delta Sur S.A. no valide el nuevo, el documento validado sigue contando, como máximo hasta el 04/03/2027. El nuevo lo revisará cada Cliente que pida este documento."));
    }

    [Theory]
    [InlineData(EstadoDocumento.Vigente, true, "Mientras Logística Delta Sur S.A. no valide el nuevo, el documento validado sigue contando, como máximo hasta el 04/03/2027. El nuevo lo revisará cada Cliente que pida este documento.")]
    [InlineData(EstadoDocumento.SinCaducidad, false, "Mientras Logística Delta Sur S.A. no valide el nuevo, el documento validado sigue contando, salvo que caduque antes. El nuevo lo revisará cada Cliente que pida este documento.")]
    [InlineData(EstadoDocumento.Vigente, false, "Mientras Logística Delta Sur S.A. no valide el nuevo, el documento validado sigue contando, salvo que caduque antes. El nuevo lo revisará cada Cliente que pida este documento.")]
    [InlineData(EstadoDocumento.Vencido, true, "El documento validado ya no acredita su vigencia. El nuevo contará cuando Logística Delta Sur S.A. lo valide. El nuevo lo revisará cada Cliente que pida este documento.")]
    public void Al_sustituir_un_Validado_el_formulario_dice_que_pasa_con_el_anterior(EstadoDocumento estado, bool conVencimiento, string aviso)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            estadoDocumento: estado, vence: conVencimiento ? new DateOnly(2027, 3, 4) : null, veredicto: Aceptado());
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos(p => p.Add(x => x.RequerimientoId, dto.Id));

        cut.WaitForAssertion(() => cut.Find("[role=dialog] [data-aviso-sustitucion]").TextContent.Should().Be(aviso));
        cut.FindAll("[role=dialog] [data-sustituta]").Should().BeEmpty();
    }

    [Fact]
    public void El_rechazo_de_un_documento_independiente_se_ve_con_su_motivo_y_se_puede_corregir()
    {
        var dto = ConSustitutaPendiente() with
        {
            PendienteDeValidacion = null,
            RechazoIndependiente = RechazadoPor("Falta la firma.") with { DocumentoOrigenId = Guid.NewGuid() },
        };

        var cut = PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: true);

        cut.Find("tbody tr").TextContent.Should().Contain("Validado").And.Contain("Estado del otro documento · Rechazado").And.NotContain("Falta la firma.");
        cut.Find("tbody .req-accion button").TextContent.Trim().Should().Be("Gestionar");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Estado del otro documento · Rechazado")
            .And.Contain("Rechazado el 10/11/2026. Motivo: Falta la firma.").And.Contain("el documento validado sigue contando");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void El_dia_del_rechazo_es_el_peninsular(bool sustituta)
    {
        var rechazo = RechazadoPor("Falta la firma.") with { FechaVeredictoUtc = new DateTime(2026, 12, 18, 23, 30, 0, DateTimeKind.Utc) };
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            veredicto: sustituta ? Aceptado() : rechazo) with
        { RechazoSustituta = sustituta ? rechazo with { DocumentoOrigenId = Guid.NewGuid() } : null };

        var cut = PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: true);

        cut.Find("[role=dialog] .det-motivo").TextContent.Should().Be("Rechazado el 19/12/2026. Motivo: Falta la firma.");
        if (!sustituta)
            cut.Find("[role=dialog] .det-historial li .det-sub").TextContent.Should().Be("Decisión del 19/12/2026 · 00:30", "es la fecha del rechazo, no la de subida");
    }

    [Fact]
    public async Task La_fila_lleva_la_referencia_del_original_que_ensena()
    {
        var dto = ConSustitutaPendiente();
        dto.OriginalParaCotejo.Should().NotBeNull("control: la lectura ofrece una referencia");

        (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Single().Original.Should().Be(dto.OriginalParaCotejo);
    }

    [Fact]
    public async Task Un_pendiente_que_es_el_propio_documento_aceptado_no_es_una_sustituta()
    {
        var dto = ConSustitutaPendiente() with { PendienteDeValidacion = new OriginalParaCorreccionTec(DocumentoOrigenId, Guid.NewGuid()) };

        (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Single().Sustituta.Should().BeNull();
    }

    /// <summary>Se pide un curso, no hay ninguno y lo cubre un documento de un tipo que el Cliente declara equivalente.</summary>
    private static RequerimientoTecDto CubiertoPorEquivalente(VeredictoRequerimientoTecDto? veredicto = null)
    {
        var pedido = Fila("Curso de trabajos en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false) with
        {
            TiposEquivalentesNombres = ["Formación en altura", "Formación PRL"],
        };
        return pedido with
        {
            Estado = EstadoRequerimientoTecSinVeredicto.PendienteDeValidar,
            EstadoDocumento = EstadoDocumento.Vigente,
            DocumentosVigentes = 1,
            Veredicto = veredicto ?? Aceptado(),
            TipoQueCubreNombre = "Formación en altura",
            SubidaDelTipoPedido = pedido,
        };
    }

    [Fact]
    public async Task Lo_que_cubre_un_equivalente_lleva_su_estado_su_nombre_y_aparte_la_subida_del_tipo_pedido()
    {
        var dto = CubiertoPorEquivalente();

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Nombre.Should().Be("Curso de trabajos en altura");
        r.DocumentoQueCubre.Should().Be("Formación en altura");
        r.TipoQueSeSube.Should().Be("Formación en altura");
        r.TambienVale.Should().Be("Formación en altura, Formación PRL");
        r.Estado.Should().Be(EstadoRequerimientoTec.Validado);
        r.Accion.Should().Be(AccionRequerimientoTec.Subir);
        var pedido = r.SubidaTipoPedido!;
        pedido.Id.Should().Be(r.Id);
        pedido.DocumentoQueCubre.Should().BeNull();
        pedido.TipoQueSeSube.Should().Be("Curso de trabajos en altura");
        pedido.Estado.Should().Be(EstadoRequerimientoTec.PendienteDeSubir);
        pedido.Accion.Should().Be(AccionRequerimientoTec.Subir);
    }

    [Fact]
    public void La_ficha_ofrece_actualizar_el_equivalente_y_subir_aparte_el_documento_pedido()
    {
        var dto = CubiertoPorEquivalente();

        var cut = PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: false);

        cut.Find("tbody [data-lo-cubre]").TextContent.Should().Be("Lo cubre: Formación en altura");
        cut.Find("tbody tr").TextContent.Should().Contain("Validado").And.NotContain("Formación PRL");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Documento que lo cubre");
        cut.Find("[role=dialog] [data-subir-pedido-aparte]").TextContent.Should()
            .Be("También puedes subir «Curso de trabajos en altura». «Formación en altura» se conserva.");
        var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var botones = cut.FindAll("[role=dialog] button");
        botones.Select(b => b.TextContent.Trim()).Should().Contain(["Actualizar documento", "Subir documento pedido"])
            .And.NotContain("Subir documento");

        botones.Single(b => b.TextContent.Trim() == "Subir documento pedido").Click();

        navegacion.Uri.Should().EndWith($"/inbound/requerimientos/{dto.Id}/subir?tipo=pedido");
    }

    [Fact]
    public void Sin_documento_la_ficha_dice_que_otros_tipos_valen_y_la_fila_no()
    {
        var cut = PantallaCon(CubiertoPorEquivalente().SubidaDelTipoPedido!, EstadoLecturaTenantTce.Lee, subir: false);

        cut.Find("tbody tr").TextContent.Should().Contain("Pendiente de subir").And.NotContain("Formación en altura");
        cut.Find("[role=dialog]").TextContent.Should().Contain("También vale").And.Contain("Formación en altura, Formación PRL");
        cut.FindAll("[role=dialog] [data-subir-pedido-aparte]").Should().BeEmpty();
        cut.FindAll("[role=dialog] button").Select(b => b.TextContent.Trim()).Should().Contain("Subir documento");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void El_formulario_envia_el_tipo_que_anuncia_con_el_original_de_ese_tipo(bool pedido)
    {
        var original = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid());
        var dto = CubiertoPorEquivalente(RechazadoPor("Falta la firma.")) with { OriginalRechazado = original };
        var subida = new SubidaQueAnota();
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"/inbound/requerimientos/{dto.Id}/subir{(pedido ? "?tipo=pedido" : "")}");

        var cut = PintarTodos(p => p.Add(x => x.RequerimientoId, dto.Id));
        cut.WaitForAssertion(() => cut.Find("[role=dialog] .sub-datos"));
        cut.FindAll("[role=dialog] [data-actualiza-equivalente]").Select(p => p.TextContent).Should().Equal(
            pedido ? [] : new[] { "Sube otro documento de tipo «Formación en altura». Es el que cubre «Curso de trabajos en altura»." });
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"));
        cut.FindAll(".sub-campos input")[0].Input("2024-01-02");
        cut.FindAll("[role=dialog] button")
            .Single(b => b.TextContent.Trim() == (pedido ? "Subir documento" : "Actualizar documento")).Click();

        cut.WaitForAssertion(() => subida.Recibida.Should().NotBeNull());
        subida.Recibida!.RequerimientoId.Should().Be(dto.Id);
        subida.Recibida.DocumentoQueCubre.Should().Be(pedido ? null : "Formación en altura");
        dto.OriginalParaCotejo!.DocumentoId.Should().Be(original.DocumentoId);
        subida.Recibida.Original.Should().Be(pedido ? null : dto.OriginalParaCotejo);
        subida.Recibida.EsperabaAlta.Should().Be(pedido);
    }

    // La pantalla abre en «Por gestionar»; estas pruebas miran la fila sea cual sea su estado, así que pintan «Todos».
    private IRenderedComponent<Requerimientos> PintarTodos(
        Action<ComponentParameterCollectionBuilder<Requerimientos>>? parametros = null)
    {
        var cut = Render<Requerimientos>(parametros);
        // La carga es asíncrona: las pestañas no están en el primer pintado.
        cut.WaitForAssertion(() => cut.FindAll("[role=tab]").Should().HaveCount(2));
        cut.FindAll("[role=tab]")[1].Click();
        return cut;
    }

    [Fact]
    public void Dos_Trabajadores_con_el_mismo_nombre_se_distinguen_en_la_lista_en_la_ficha_y_al_subir()
    {
        var uno = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false) with { SujetoDocumento = "****678Z" };
        var otro = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false) with { SujetoDocumento = "****001R" };
        Services.AddSingleton<IMediator>(new MediadorDePrueba([uno, otro]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos();
        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        foreach (var (documento, ajeno) in new[] { ("****678Z", "****001R"), ("****001R", "****678Z") })
        {
            var fila = cut.FindAll("tbody tr").Single(f => f.TextContent.Contains($"Luis Gómez Ara · {documento}", StringComparison.Ordinal));
            fila.TextContent.Should().NotContain(ajeno);
            fila.QuerySelectorAll("[aria-label]").Select(e => e.GetAttribute("aria-label"))
                .Should().Contain(e => e!.Contains($"Luis Gómez Ara · {documento}", StringComparison.Ordinal));
        }

        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("****001R", StringComparison.Ordinal))
            .QuerySelector(".req-nombre")!.Click();
        cut.WaitForAssertion(() => cut.Find("[role=dialog]").TextContent.Should().Contain("Luis Gómez Ara · ****001R"));

        var subida = PintarTodos(p => p.Add(x => x.RequerimientoId, otro.Id));
        subida.WaitForAssertion(() => subida.Find("[role=dialog]").TextContent
            .Should().Contain("Luis Gómez Ara · ****001R").And.NotContain("****678Z"));
    }

    [Theory]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, true, true, true)]
    [InlineData(EstadoLecturaTenantTce.RevocadaPorTi, true, false, true)]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, true, false, false)]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, false, true, false)]
    [InlineData(EstadoLecturaTenantTce.SinConfirmar, true, false, false)]
    public void La_ficha_de_un_Guardado_enlaza_a_Quien_lee_solo_si_alli_se_puede_resolver(
        EstadoLecturaTenantTce lectura, bool cuentaPropia, bool puedeConceder, bool enlace)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true);
        var panorama = LecturaParaEntregaTec.Panorama(ContratoId, lectura) with
        {
            TieneCuentaPropiaAdministradora = cuentaPropia,
            Autorizante = puedeConceder ? new EmpresaAutorizanteTec("Montajes Moncayo S.L.", "B00000000") : null,
        };
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]) { Panorama = panorama });
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos();
        cut.WaitForAssertion(() => cut.Find("tbody tr"));
        cut.Find("tbody .req-nombre").Click();

        cut.WaitForAssertion(() =>
        {
            var ficha = cut.Find("[role=dialog]");
            ficha.TextContent.Should().Contain("Guardado");
            ficha.QuerySelectorAll("a[data-enlace-quien-lee][href='/inbound/quien-lee']").Should().HaveCount(enlace ? 1 : 0);
        });
    }

    private IRenderedComponent<Requerimientos> PantallaCon(RequerimientoTecDto dto, EstadoLecturaTenantTce lectura, bool subir)
    {
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]) { Panorama = LecturaParaEntregaTec.Panorama(ContratoId, lectura) });
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        var cut = PintarTodos(p => p.Add(x => x.RequerimientoId, subir ? dto.Id : Guid.Empty));
        cut.WaitForAssertion(() => cut.Find("tbody tr"));
        if (!subir)
            cut.Find("tbody .req-nombre").Click();
        cut.WaitForAssertion(() => cut.Find("[role=dialog]"));
        return cut;
    }

    [Theory]
    [InlineData("Falta la firma.", false, "Rechazado", "Rechazado el 10/11/2026. Motivo: Falta la firma.")]
    [InlineData("Falta la firma.", true, "Incompleto", "Marcado como incompleto el 10/11/2026. Motivo: Falta la firma.")]
    [InlineData(null, false, "Rechazado", null)]
    public void El_formulario_explica_el_rechazo_de_la_sustituta_y_calla_el_motivo_que_no_llega(
        string? motivo, bool incompleto, string estado, string? explicacion)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true, veredicto: Aceptado()) with
        {
            RechazoSustituta = RechazadoPor(motivo) with { DocumentoOrigenId = Guid.NewGuid(), EsIncompleto = incompleto },
        };

        var cut = PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: true);

        cut.Find("[role=dialog] [data-sustituta]").TextContent.Should().Be($"Estado del otro documento · {estado}");
        cut.FindAll("[role=dialog] .det-motivo").Select(p => p.TextContent).Should().Equal(explicacion is null ? [] : [explicacion]);
    }

    [Fact]
    public void Con_el_Validado_vencido_y_una_sustituta_a_la_espera_el_formulario_avisa_de_que_la_reemplaza()
    {
        var cut = PantallaCon(ConSustitutaPendiente(EstadoDocumento.Vencido), EstadoLecturaTenantTce.Lee, subir: true);

        cut.Find("[role=dialog]").TextContent.Should().Contain("Si subes uno nuevo, lo reemplaza.");
    }

    private sealed class SubidaQueAnota : ISubidaDocumentoTenantTec
    {
        public bool Disponible => true;
        public SolicitudSubidaTec? Recibida { get; private set; }

        public Task<RespuestaSubidaTec> SubirAsync(SolicitudSubidaTec solicitud, CancellationToken ct = default)
        {
            Recibida = solicitud;
            return Task.FromResult(new RespuestaSubidaTec(ResultadoSubidaTec.Error));
        }
    }

    /// <summary>
    /// Quinta y sexta ronda de Codex en la PR 731: la fila enseña A y la subida sustituye B. Del DTO de Application al servicio de
    /// subida, por el adaptador real. Que el comando sustituya B lo prueba SubirDocumentoRequerimientoTecCommandTests.
    /// </summary>
    [Theory]
    [InlineData("rechazado")]
    [InlineData("rechazado y subido el mismo día")]
    [InlineData("validado con otro rechazado")]
    [InlineData("vencido sin validar")]
    [InlineData("sin documento")]
    [InlineData("a la espera")]
    public async Task El_formulario_identifica_el_mismo_original_que_envia_y_no_el_de_la_fila(string caso)
    {
        var deA = caso == "rechazado y subido el mismo día"
            ? new FechasDelOriginalTec(new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc), new DateOnly(2026, 12, 3))
            : new FechasDelOriginalTec(new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc), new DateOnly(2026, 11, 1));
        // 23:30 UTC ya es el día siguiente en la península.
        var b = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid())
        {
            Fechas = new(new DateTime(2026, 12, 4, 23, 30, 0, DateTimeKind.Utc), new DateOnly(2026, 12, 3)),
        };
        var validado = caso.StartsWith("validado", StringComparison.Ordinal);
        var rechazado = caso.StartsWith("rechazado", StringComparison.Ordinal);
        var aLaEspera = caso == "a la espera";
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: validado || rechazado || aLaEspera,
            veredicto: validado ? Aceptado() : rechazado ? RechazadoPor("Falta la firma.") : null) with
        {
            PendienteDeValidacion = aLaEspera ? b : null,
            OriginalRechazado = caso == "sin documento" || aLaEspera ? null : b,
            RechazoIndependiente = validado ? RechazadoPor("Falta la firma.") with { DocumentoOrigenId = b.DocumentoId } : null,
        };
        var filas = new List<RequerimientoTecDto> { dto };
        var subida = new SubidaQueAnota();
        Services.AddSingleton<IMediator>(new MediadorDePrueba(filas));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec>(_ => subida);
        var cut = PintarTodos(p => p.Add(x => x.RequerimientoId, dto.Id));
        cut.WaitForAssertion(() => cut.Find("[role=dialog] .sub-datos"));
        var visto = cut.FindComponent<SubirDocumento>().Instance.Requerimiento!.Original;
        string[] esperado = caso == "sin documento" ? []
            : ["Documento que se sustituye: subido el 05/12/2026 · 00:30, emitido el 03/12/2026."];
        string[] Pintado() => cut.FindAll("[role=dialog] [data-documento-sustituido]").Select(p => p.TextContent).ToArray();
        Pintado().Should().Equal(esperado);

        // La lista se relee con el formulario abierto y la fila pasa a llevar otro original, con las fechas de A.
        var deAhora = new OriginalParaCorreccionTec(DocumentoOrigenId, Guid.NewGuid()) { Fechas = deA };
        filas[0] = aLaEspera ? dto with { PendienteDeValidacion = deAhora } : dto with { OriginalRechazado = deAhora };
        await cut.InvokeAsync(() => cut.FindComponent<SubirDocumento>().Instance.OnSubidaTrasCierre.InvokeAsync());
        cut.WaitForAssertion(() => cut.FindComponent<SubirDocumento>().Instance.Requerimiento!.Original!.DocumentoId
            .Should().Be(DocumentoOrigenId, "control: la lista se ha releído"));
        Pintado().Should().Equal(esperado);
        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("%PDF", "uno.pdf"));
        cut.FindAll(".sub-campos input")[0].Input("2024-01-02");
        cut.FindAll("[role=dialog] button").Single(x => x.TextContent.Trim() == "Subir documento").Click();

        cut.WaitForAssertion(() => subida.Recibida.Should().NotBeNull());
        subida.Recibida!.Original.Should().BeSameAs(visto, "se envía el mismo objeto del que salen las fechas");
        subida.Recibida.Original?.DocumentoId.Should().Be(b.DocumentoId);
        subida.Recibida.EsperabaAlta.Should().Be(caso == "sin documento");
    }

    [Theory]
    [InlineData("pendiente de subir con otro original", 1, true, false)]
    [InlineData("pendiente de subir con un original vencido", 0, true, false)]
    [InlineData("sin documento", 0, false, true)]
    [InlineData("bloqueada por otro original", 1, false, false)]
    [InlineData("bloqueada por varios originales", 2, false, false)]
    [InlineData("a la espera de validación", 1, false, false)]
    public void El_detalle_no_niega_los_documentos_que_hay(string caso, int vigentes, bool conOriginal, bool sinDocumentos)
    {
        var original = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid());
        var aLaEspera = caso == "a la espera de validación";
        var bloqueada = caso.StartsWith("bloqueada", StringComparison.Ordinal);
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: aLaEspera) with
        {
            DocumentosVigentes = vigentes,
            AdmiteSubida = !bloqueada,
            OtroOriginalVigente = caso == "bloqueada por otro original",
            OriginalRechazado = conOriginal ? original : null,
            PendienteDeValidacion = aLaEspera ? original : null,
        };

        var detalle = PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: false).Find("[role=dialog]");

        detalle.TextContent.Contains("Todavía no has subido ningún documento.").Should().Be(sinDocumentos);
        detalle.TextContent.Contains("Sin documentos anteriores.").Should().Be(sinDocumentos);
        detalle.QuerySelectorAll("[data-ver-original]").Length.Should().Be(conOriginal || aLaEspera ? 1 : 0);
        detalle.QuerySelectorAll("iframe, .det-visor a").Should().BeEmpty();
    }

    [Fact]
    public void Sin_entrega_el_detalle_dice_que_la_sustituta_guardada_no_se_valida()
    {
        var cut = PantallaCon(ConSustitutaPendiente(), EstadoLecturaTenantTce.RevocadaPorTi, subir: false);

        cut.Find("[role=dialog] [data-sustituta]").TextContent.Should().Contain("Estado del otro documento · Guardado");
        cut.Find("[role=dialog] p[role=note]").TextContent.Should().Contain("Ahora mismo no se entregan ni se validan.");
    }

    [Theory]
    [InlineData(EstadoRevisionNivelTec.Rechazada, EstadoRequerimientoTec.Rechazado, 1)]
    [InlineData(EstadoRevisionNivelTec.Incompleta, EstadoRequerimientoTec.Incompleto, 1)]
    [InlineData(EstadoRevisionNivelTec.Rechazada, EstadoRequerimientoTec.Rechazado, 0)]
    [InlineData(EstadoRevisionNivelTec.Incompleta, EstadoRequerimientoTec.Incompleto, 0)]
    public async Task Un_Validado_que_hay_que_corregir_para_el_pago_lo_dice_y_permite_subir(
        EstadoRevisionNivelTec revision, EstadoRequerimientoTec esperado, int vigentes)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true, veredicto: Aceptado()) with
        {
            SubsanacionPago = new RevisionNivelTecDto(Guid.NewGuid(), revision, FechaVeredicto, false),
            DocumentosVigentes = vigentes,
            Estado = vigentes == 0 ? EstadoRequerimientoTecSinVeredicto.PendienteDeSubir : EstadoRequerimientoTecSinVeredicto.PendienteDeValidar,
        };

        var cut = PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: true);
        cut.Find("tbody [data-revision-pago]").TextContent.Should().Be($"Revisión para el pago: {esperado}");
        cut.Find("tbody .req-accion button").TextContent.Trim().Should().Be("Gestionar", "corregir para el pago es una tarea pendiente");
        cut.Find("[role=dialog] [data-revision-pago]").TextContent.Should().Be($"Revisión para el pago: {esperado}");

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Single();
        r.Estado.Should().Be(EstadoRequerimientoTec.Validado);
        r.RevisionParaElPago.Should().Be(esperado);
        r.Accion.Should().Be(AccionRequerimientoTec.Subir);
    }

    [Theory]
    [InlineData("es", "Registro sin archivo que se sustituye: creado el 05/12/2026 · 00:30, emitido el 03/12/2026.")]
    [InlineData("ca-ES", "Registre sense arxiu que se substitueix: creat el 05/12/2026 · 00:30, emès el 03/12/2026.")]
    public async Task Con_la_aceptada_en_vigor_se_puede_completar_el_registro_sin_archivo_que_la_sucede(string cultura, string texto)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true, veredicto: Aceptado()) with
            {
                DocumentosVigentes = 0,
                RegistroSinArchivo = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid())
                {
                    Fechas = new(new DateTime(2026, 12, 4, 23, 30, 0, DateTimeKind.Utc), new DateOnly(2026, 12, 3)) { SinArchivo = true },
                },
            };

            PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: true).FindAll("[role=dialog] [data-documento-sustituido]")
                .Should().ContainSingle().Which.TextContent.Should().Be(texto);
            (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Single().Accion.Should().Be(AccionRequerimientoTec.Subir);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void Sin_documento_Validado_el_formulario_no_habla_de_sustituir()
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false);
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos(p => p.Add(x => x.RequerimientoId, dto.Id));

        cut.WaitForAssertion(() => cut.Find("[role=dialog] .sub-datos"));
        cut.FindAll("[data-aviso-sustitucion]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, AccionRequerimientoTec.Subir)]
    [InlineData(false, AccionRequerimientoTec.Ninguna)]
    public async Task Incompleto_conserva_el_motivo_y_el_historial_y_respeta_si_admite_subida(
        bool admiteSubida, AccionRequerimientoTec accion)
    {
        const string motivo = "Falta la segunda página.";
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            veredicto: RechazadoPor(motivo) with { EsIncompleto = true }) with
        { AdmiteSubida = admiteSubida };

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.Incompleto);
        r.Motivo.Should().Be(motivo);
        r.AdmiteSubida.Should().Be(admiteSubida);
        r.Accion.Should().Be(accion);
        r.Historial.Should().ContainSingle().Which.Should().Be(new VersionDocumentoTec(
            DocumentoOrigenId, FechaVeredicto, EstadoRequerimientoTec.Incompleto,
            SubidoPor: null, AportadoPorAutorizacionUnica: false, Motivo: motivo, Emision: null));
    }

    [Fact]
    public void El_enlace_de_Inicio_abre_el_detalle_sin_tocar_la_lista_de_todos_los_Clientes()
    {
        var primero = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", false, cliente: "Almacenes");
        var dto = Fila("Formación", SujetoRequerimientoTec.Trabajador, "Ana", true, cliente: "Transportes",
            veredicto: RechazadoPor("Falta el sello."));
        Services.AddSingleton<IMediator>(new MediadorDePrueba([primero, dto]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>()
            .NavigateTo($"/inbound/requerimientos?detalle={dto.Id}");

        var cut = PintarTodos();

        cut.WaitForAssertion(() =>
        {
            cut.FindAll("tbody .req-nombre").Select(b => b.TextContent).Should().Equal("Formación", "Seguro");
            cut.Find("[role=dialog] .det-motivo").TextContent.Should().Contain("Falta el sello.");
        });
    }

    [Fact]
    public void El_detalle_de_un_documento_incompleto_indica_que_falta_sin_rotularlo_como_rechazo_ordinario()
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            veredicto: RechazadoPor("Falta la segunda página.") with { EsIncompleto = true });
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos();
        cut.WaitForAssertion(() => cut.Find("tbody tr").TextContent.Should().Contain("Incompleto"));
        cut.Find("tbody .req-nombre").Click();

        cut.WaitForAssertion(() => cut.Find("[role=dialog] .det-motivo").TextContent.Should().Be("Motivo: Falta la segunda página."));
    }

    [Fact]
    public void La_fila_y_la_nueva_subida_distinguen_Incompleto_del_rechazo_ordinario()
    {
        const string motivo = "Falta la segunda página.";
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara",
            conDocumento: true, veredicto: RechazadoPor(motivo) with { EsIncompleto = true });
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos(p => p.Add(x => x.RequerimientoId, dto.Id));

        cut.WaitForAssertion(() =>
        {
            cut.Find("tbody tr").TextContent.Should().Contain("Incompleto").And.NotContain(motivo);
            var formulario = cut.Find("[role=dialog]");
            formulario.QuerySelectorAll(".det-historial li").Should().ContainSingle().Which.TextContent.Should().Contain("Incompleto");
            formulario.QuerySelector(".det-motivo")!.TextContent.Should().Contain("Marcado como incompleto").And.Contain(motivo);
        });
    }

    [Fact]
    public async Task El_rechazo_por_reingreso_permite_subir_sin_inventar_ni_motivo_ni_version_rechazada()
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false)
            with
        { Estado = EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso };
        var fila = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Single();

        fila.Estado.Should().Be(EstadoRequerimientoTec.Rechazado);
        fila.Accion.Should().Be(AccionRequerimientoTec.Subir);
        fila.HayDocumento.Should().BeFalse();
        fila.Motivo.Should().BeNull();
        fila.Historial.Should().BeEmpty();
    }

    [Theory]
    [InlineData("El escaneo no se lee en la segunda página.")]
    [InlineData(null)]
    public async Task Con_el_documento_Rechazado_es_Rechazado_con_su_motivo_si_lo_hay_y_la_accion_Subir(string? motivo)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            vence: new DateOnly(2027, 3, 4), veredicto: RechazadoPor(motivo));

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.Rechazado);
        r.Motivo.Should().Be(motivo, "el motivo de un documento de salud ya llega callado desde la base");
        r.Accion.Should().Be(AccionRequerimientoTec.Subir, "hay que subir otro documento");
        r.HayDocumento.Should().BeTrue();
        r.Vigencia.Should().Be(VigenciaRequerimientoTec.Vigente);
        r.Historial.Should().ContainSingle().Which.Should().Be(new VersionDocumentoTec(
            DocumentoOrigenId, FechaVeredicto, EstadoRequerimientoTec.Rechazado,
            SubidoPor: null, AportadoPorAutorizacionUnica: false, Motivo: motivo, Emision: null));
    }

    [Theory]
    [InlineData("El escaneo no se lee en la segunda página.")]
    [InlineData(null)]
    public void La_nueva_subida_muestra_el_rechazo_y_solo_el_motivo_permitido(string? motivo)
    {
        var esSalud = motivo is null;
        var dto = Fila(esSalud ? "Aptitud médica" : "Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara",
            conDocumento: true, veredicto: RechazadoPor(motivo)) with
        { EsAptitudMedica = esSalud };
        Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos(p => p.Add(x => x.RequerimientoId, dto.Id));

        cut.WaitForAssertion(() =>
        {
            var formulario = cut.Find("[role=dialog]");
            formulario.QuerySelectorAll(".det-historial li").Should().ContainSingle().Which.TextContent.Should().Contain("Rechazado");
            var aviso = formulario.QuerySelector(".det-motivo");
            aviso!.TextContent.Should().Contain(motivo ?? "Vuelve a subirlo con las fechas correctas.",
                "el rechazo de salud llega sin motivo: solo se dice qué hacer");
        });
    }

    [Fact]
    public async Task Sin_documento_vigente_un_veredicto_no_cambia_Pendiente_de_subir()
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false,
            veredicto: RechazadoPor("Motivo que no debe salir."));

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.PendienteDeSubir);
        r.Motivo.Should().BeNull();
    }

    [Theory]
    [InlineData(true, EstadoRequerimientoTec.Rechazado)]
    [InlineData(false, EstadoRequerimientoTec.Validado)]
    public async Task Si_el_requerimiento_no_admite_subida_el_veredicto_se_muestra_sin_la_accion_Subir(
        bool rechazado, EstadoRequerimientoTec estado)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            estadoDocumento: rechazado ? EstadoDocumento.Vigente : EstadoDocumento.Vencido,
            veredicto: rechazado ? RechazadoPor("Falta el sello de la entidad.") : Aceptado()) with
        {
            AdmiteSubida = false,
        };

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(estado);
        r.Accion.Should().Be(AccionRequerimientoTec.Ninguna);
    }

    [Fact]
    public void La_pantalla_ensena_Validado_Rechazado_con_motivo_y_Pendiente_de_validar_con_su_vigencia()
    {
        var mediador = new MediadorDePrueba(
        [
            Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
                vence: new DateOnly(2027, 3, 4), veredicto: Aceptado()),
            Fila("Alta en la Seguridad Social", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
                vence: new DateOnly(2027, 5, 6), veredicto: RechazadoPor("Falta el sello de la entidad.")),
            Fila("Seguro de responsabilidad civil", SujetoRequerimientoTec.Empresa, "Montajes Moncayo S.L.", conDocumento: true,
                vence: new DateOnly(2027, 7, 8)),
        ]);
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(3));
        var filas = cut.FindAll("tbody tr");
        var validado = filas.Single(f => f.TextContent.Contains("Formación en altura"));
        validado.TextContent.Should().Contain("Validado").And.Contain("Vigente").And.NotContain("Motivo");
        validado.QuerySelectorAll(".req-accion button").Should().ContainSingle(b => b.TextContent.Trim() == "Gestionar");
        var rechazado = filas.Single(f => f.TextContent.Contains("Alta en la Seguridad Social"));
        rechazado.TextContent.Should().Contain("Rechazado").And.NotContain("Motivo", "el motivo se lee en la ficha y en el panel de subida");
        rechazado.QuerySelectorAll(".req-accion button").Should().ContainSingle(b => b.TextContent.Trim() == "Gestionar");
        var pendiente = filas.Single(f => f.TextContent.Contains("Seguro de responsabilidad civil"));
        pendiente.TextContent.Should().Contain("Pendiente de validar").And.NotContain("Validado ");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_refresco_retira_y_recupera_el_enlace_sin_cambiar_el_documento_guardado(bool sustituta)
    {
        var fila = sustituta ? ConSustitutaPendiente() : Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", conDocumento: true);
        var panorama = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.RevocadaPorTi);
        var mediador = new MediadorDePrueba([fila]) { Panorama = panorama };
        var servicio = Adaptador(mediador);
        var inicial = (await servicio.ListarAsync()).Single();
        inicial.SeResuelveEnQuienLee.Should().BeTrue();
        var cut = Render<DetalleRequerimiento>(p => p.Add(x => x.Requerimiento, inicial).Add(x => x.Visible, true));
        cut.Find("[data-enlace-quien-lee]").GetAttribute("href").Should().Be("/inbound/quien-lee");

        foreach (var permite in new[] { false, true })
        {
            mediador.Panorama = panorama with { TieneCuentaPropiaAdministradora = permite };
            var actual = (await servicio.ListarAsync(refresco: true)).Single();
            mediador.SoloEntrega.Should().BeFalse();
            actual.SeResuelveEnQuienLee.Should().Be(permite);
            (sustituta ? actual.Sustituta!.Estado : actual.Estado).Should().Be(EstadoRequerimientoTec.Guardado);
            cut.Render(p => p.Add(x => x.Requerimiento, actual).Add(x => x.Visible, true));
            cut.FindAll("[data-enlace-quien-lee]").Should().HaveCount(permite ? 1 : 0);
        }
        mediador.ConsultasLectura.Should().Be(3);
    }

    [Fact]
    public async Task El_refresco_sin_consentimiento_conserva_la_fila_sin_entrega_igual_que_la_carga_inicial()
    {
        var fila = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", conDocumento: true);
        var inicial = new MediadorDePrueba([fila])
        {
            Panorama = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.SinConsentimiento),
        };
        var refresco = new MediadorDePrueba([fila]) { Panorama = new QuienLeeDto(null, [], false) };

        var carga = await Adaptador(inicial).ListarAsync();
        var filas = await Adaptador(refresco).ListarAsync(refresco: true);

        refresco.SoloEntrega.Should().BeFalse("el documento guardado puede requerir autorización");
        carga.Should().ContainSingle().Which.Entrega.Should().Be(EstadoEntregaTec.SinEntrega);
        var actual = filas.Should().ContainSingle().Which;
        actual.Id.Should().Be(carga[0].Id);
        actual.Entrega.Should().Be(carga[0].Entrega);
    }

    [Fact]
    public async Task La_fila_lleva_el_inicio_del_contrato_y_el_refresco_sin_contratos_no_lo_pierde()
    {
        var fila = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", conDocumento: false);
        var panorama = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.SinConsentimiento);
        var mediador = new MediadorDePrueba([fila]) { Panorama = panorama };
        var adaptador = Adaptador(mediador);

        var carga = await adaptador.ListarAsync();
        // Sin consentimiento, el refresco (solo la entrega) llega sin contratos.
        mediador.Panorama = new QuienLeeDto(null, [], false);
        var refresco = await adaptador.ListarAsync(refresco: true);

        var inicio = panorama.TenantsTce[0].Contratos[0].FechaInicio;
        carga.Should().ContainSingle().Which.InicioContrato.Should().Be(inicio);
        refresco.Should().ContainSingle().Which.InicioContrato.Should().Be(inicio);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_refresco_distingue_el_fallo_de_la_denegacion_con_y_sin_acciones(bool conDocumento)
    {
        var fila = Fila("Seguro", SujetoRequerimientoTec.Empresa, "Montajes", conDocumento: conDocumento);
        var fallo = new MediadorDePrueba([fila]) { FallaLectura = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Adaptador(fallo).ListarAsync(refresco: true));
        fallo.SoloEntrega.Should().Be(!conDocumento);
        var denegado = new MediadorDePrueba([fila]) { Panorama = null };
        await Assert.ThrowsAsync<AccesoListadoDenegadoException>(() => Adaptador(denegado).ListarAsync());
        await Assert.ThrowsAsync<AccesoListadoDenegadoException>(() => Adaptador(denegado).ListarAsync(refresco: true));
    }

    [Fact]
    public async Task Sin_documento_es_Pendiente_de_subir_con_la_accion_Subir()
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false);

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Id.Should().Be(dto.Id);
        r.ClienteEmpresarial.Should().Be("Logística Delta Sur S.A.");
        r.Nombre.Should().Be("Formación en altura");
        r.Empresa.Should().Be("Montajes Moncayo S.L.");
        r.Entidad.Should().Be(EntidadRequerimientoTec.Trabajador);
        r.ReferenciaEntidad.Should().Be("Luis Gómez Ara");
        r.Centro.Should().Be("Planta Zaragoza Norte");
        r.Estado.Should().Be(EstadoRequerimientoTec.PendienteDeSubir);
        r.Vigencia.Should().Be(VigenciaRequerimientoTec.SinVigencia);
        r.Accion.Should().Be(AccionRequerimientoTec.Subir);
        r.HayDocumento.Should().BeFalse();
        r.Criterio.Should().Be("Certificado vigente");
        r.Motivo.Should().BeNull();
        r.Historial.Should().BeEmpty();
        r.Lectura.Should().BeEmpty();
        r.Niveles.Should().ContainSingle().Which.Nivel.Should().Be("Centro");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task La_lista_y_el_detalle_solo_ofrecen_Subir_si_el_requerimiento_la_admite(bool admiteSubida)
    {
        var fila = Fila("Procedimiento de trabajo en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false)
            with
        { AdmiteSubida = admiteSubida };
        Services.AddSingleton<IMediator>(new MediadorDePrueba([fila]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos();
        var selector = $"tr[data-requerimiento='{fila.Id}']";
        await cut.WaitForAssertionAsync(() => cut.Find(selector).TextContent.Should().Contain("Pendiente de subir"));

        cut.FindAll($"{selector} .req-accion button").Select(b => b.TextContent.Trim()).Should().Equal("Gestionar");

        cut.Find($"{selector} .req-nombre").Click();
        await cut.WaitForAssertionAsync(() => cut.Find("[role=dialog]").TextContent.Should().Contain(fila.TipoDocumentoNombre));
        var detalle = cut.Find("[role=dialog]");
        detalle.TextContent.Should().Contain("Todavía no has subido ningún documento.")
            .And.NotContain("No hay que subir ningún documento.");
        detalle.QuerySelectorAll("button").Count(b => b.TextContent.Trim() == "Subir documento")
            .Should().Be(admiteSubida ? 1 : 0);
    }

    [Theory]
    [InlineData(ProblemaTipoPropioTec.Falta, "es", "No se puede subir todavía: falta el tipo de documento «Formación en altura» en tu catálogo. Un Administrador puede crearlo en Tipos de documento, con ese mismo nombre y para Trabajador.")]
    [InlineData(ProblemaTipoPropioTec.Falta, "ca-ES", "Encara no es pot pujar: falta el tipus de document «Formación en altura» al teu catàleg. Un Administrador el pot crear a Tipus de document, amb aquest mateix nom i per a Treballador.")]
    [InlineData(ProblemaTipoPropioTec.FaltaSinRemedioPropio, "es", "No se puede subir desde aquí: falta el tipo de documento «Formación en altura» en tu catálogo y crearlo a mano no serviría. Pregunta al Cliente cómo entregarlo.")]
    [InlineData(ProblemaTipoPropioTec.FaltaSinRemedioPropio, "ca-ES", "No es pot pujar des d'aquí: falta el tipus de document «Formación en altura» al teu catàleg i crear-lo a mà no serviria. Pregunta al Client com lliurar-lo.")]
    [InlineData(ProblemaTipoPropioTec.NoUtilizable, "es", "No se puede subir desde aquí: en tu catálogo, «Formación en altura» está archivado, repetido, escrito de otra forma o no es para este sujeto. Pide a Soporte TALVEG que lo revise.")]
    [InlineData(ProblemaTipoPropioTec.NoUtilizable, "ca-ES", "No es pot pujar des d'aquí: al teu catàleg, «Formación en altura» està arxivat, repetit, escrit d'una altra manera o no és per a aquest subjecte. Demana a Suport TALVEG que ho revisi.")]
    [InlineData(ProblemaTipoPropioTec.NombrePedidoNoValido, "es", "No se puede subir todavía: el Cliente pide «Formación en altura». Avísale para que pida el tipo «Certificado de aptitud médica», escrito exactamente así; si su catálogo no lo tiene, que escriba a Soporte TALVEG.")]
    [InlineData(ProblemaTipoPropioTec.NombrePedidoNoValido, "ca-ES", "Encara no es pot pujar: el Client demana «Formación en altura». Avisa'l perquè demani el tipus «Certificado de aptitud médica», escrit exactament així; si el seu catàleg no el té, que escrigui a Suport TALVEG.")]
    [InlineData(ProblemaTipoPropioTec.DeSalud, "es", "No se puede subir desde aquí: en tu catálogo, «Formación en altura» está protegido como dato de salud.")]
    [InlineData(null, "es", null)]
    public async Task Si_el_catalogo_propio_no_da_el_tipo_la_lista_y_el_detalle_dicen_cual_falta(
        ProblemaTipoPropioTec? problema, string cultura, string? texto)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false) with
            { AdmiteSubida = problema is null, ProblemaTipoPropio = problema };
            Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
            Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
            Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
            string[] esperado = texto is null ? [] : [texto];

            var cut = PintarTodos();

            await cut.WaitForAssertionAsync(() => cut.Find("tbody tr").TextContent.Should().Contain(dto.TipoDocumentoNombre));
            cut.FindAll("tbody [data-problema-tipo]").Should().BeEmpty("la fila no lleva textos de motivo: se leen en la ficha");
            cut.FindAll("tbody .req-accion button").Should().ContainSingle();
            cut.Find("tbody .req-nombre").Click();
            await cut.WaitForAssertionAsync(() => cut.Find("[role=dialog]").TextContent.Should().Contain(dto.TipoDocumentoNombre));
            cut.FindAll("[role=dialog] [data-problema-tipo]").Select(e => e.TextContent.Trim()).Should().Equal(esperado);
            if (problema is not null)
                BotonesParaSubir(cut).Should().BeEmpty();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData(true, "es", false)]
    [InlineData(true, "es", true)]
    [InlineData(true, "ca-ES", true)]
    [InlineData(false, "es", true)]
    public async Task Si_el_vigente_no_es_el_que_ensena_la_fila_la_lista_y_el_detalle_explican_por_que_no_se_puede_subir(
        bool otroVigente, string cultura, bool validado)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
                veredicto: validado ? Aceptado() : RechazadoPor("Falta la firma.")) with
            { AdmiteSubida = !otroVigente, OtroOriginalVigente = otroVigente };
            Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
            Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
            Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();
            string[] esperado = !otroVigente ? [] : [cultura == "es"
                ? "Desde aquí no puedes subir otro documento: tienes uno vigente que no es el que muestra esta fila. Puedes renovarlo en Documentos."
                : "Des d'aquí no pots pujar cap altre document: en tens un de vigent que no és el que mostra aquesta fila. El pots renovar a Documents."];

            var cut = PintarTodos();

            await cut.WaitForAssertionAsync(() => cut.Find("tbody tr").TextContent.Should().Contain(dto.TipoDocumentoNombre));
            cut.FindAll("tbody [data-otro-vigente]").Should().BeEmpty("la fila no lleva textos de motivo: se leen en la ficha");
            cut.FindAll("tbody .req-accion button").Should().ContainSingle();
            cut.Find("tbody .req-nombre").Click();
            await cut.WaitForAssertionAsync(() => cut.Find("[role=dialog]").TextContent.Should().Contain(dto.TipoDocumentoNombre));
            cut.FindAll("[role=dialog] [data-otro-vigente]").Select(e => e.TextContent.Trim()).Should().Equal(esperado);
            if (otroVigente)
                BotonesParaSubir(cut).Should().BeEmpty();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData(EstadoLecturaTenantTce.Lee, EstadoRequerimientoTec.PendienteDeValidar)]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, EstadoRequerimientoTec.Guardado)]
    public async Task Con_un_documento_a_la_espera_la_ficha_tambien_dice_por_que_no_se_puede_subir_otro(
        EstadoLecturaTenantTce lectura, EstadoRequerimientoTec esperado)
    {
        var fila = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true) with
        { AdmiteSubida = false, ProblemaTipoPropio = ProblemaTipoPropioTec.NoUtilizable };
        var mediador = new MediadorDePrueba([fila]) { Panorama = LecturaParaEntregaTec.Panorama(ContratoId, lectura) };

        var r = (await Adaptador(mediador).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(esperado);
        r.ProblemaTipo.Should().Be(ProblemaTipoPropioTec.NoUtilizable);
        r.Accion.Should().Be(AccionRequerimientoTec.Ninguna);
    }

    private static IEnumerable<string> BotonesParaSubir<T>(IRenderedComponent<T> cut) where T : Microsoft.AspNetCore.Components.IComponent =>
        cut.FindAll("[role=dialog] button, [role=dialog] a").Select(e => e.TextContent.Trim())
            .Where(t => t.StartsWith("Subir", StringComparison.Ordinal) || t.StartsWith("Pujar", StringComparison.Ordinal));

    [Theory]
    [InlineData(EstadoLecturaTenantTce.Lee, EstadoRequerimientoTec.PendienteDeValidar)]
    [InlineData(EstadoLecturaTenantTce.SinConsentimiento, EstadoRequerimientoTec.Guardado)]
    public async Task Una_aptitud_con_veredicto_aceptado_se_ve_igual_que_una_a_la_espera(
        EstadoLecturaTenantTce lectura, EstadoRequerimientoTec esperado)
    {
        // La función de base no entrega el veredicto de salud; si llegara, la pantalla tampoco lo enseña.
        var dto = PendienteDeValidar(aptitud: true);
        var mediador = new MediadorDePrueba([dto with { Veredicto = Aceptado() }, dto])
        { Panorama = LecturaParaEntregaTec.Panorama(ContratoId, lectura) };

        var filas = await Adaptador(mediador).ListarAsync();

        filas.Select(f => f.Estado).Should().Equal(esperado, esperado);
        filas.Select(f => f.Accion).Distinct().Should().ContainSingle();
    }

    private const string VariosVigentes =
        "Desde aquí no puedes subir otro documento: tienes 2 vigentes de este tipo. En Documentos, deja solo el que quieras entregar.";

    private static RequerimientoTecDto NoAdmite(RequerimientoTecDto fila, int vigentes, params string[] ambitos) => fila with
    {
        AdmiteSubida = false,
        DocumentosVigentes = vigentes,
        Niveles = ambitos.Select(a => new NivelRequerimientoTecDto(Guid.NewGuid(), "DeCentro", a)).ToList(),
    };

    [Theory]
    [InlineData(2, new[] { "GeneralTec" }, "es", VariosVigentes)]
    [InlineData(2, new[] { "EspecificoCentro" }, "es", VariosVigentes)]
    [InlineData(2, new[] { "GeneralTec" }, "ca-ES", "Des d’aquí no pots pujar cap altre document: en tens 2 de vigents d’aquest tipus. A Documents, deixa només el que vulguis lliurar.")]
    [InlineData(0, new[] { "GeneralTec", "EspecificoCentro" }, "es", "Este requerimiento está bloqueado. Consulta con el Cliente cómo entregar el documento específico para este Centro.")]
    [InlineData(0, new[] { "EspecificoCentro" }, "ca-ES", "Aquest requeriment està bloquejat. Consulta amb el Client com lliurar el document específic per a aquest Centre.")]
    [InlineData(0, new[] { "EspecificoTce" }, "es", "Este requerimiento está bloqueado. Consulta con el Cliente cómo entregar el documento específico para su Empresa.")]
    public async Task La_ficha_dice_por_que_no_se_puede_subir_y_la_fila_no(int vigentes, string[] ambitos, string cultura, string texto)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var dto = NoAdmite(Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: vigentes > 0), vigentes, ambitos);
            Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
            Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
            Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

            var cut = PintarTodos();

            await cut.WaitForAssertionAsync(() => cut.Find("tbody tr").TextContent.Should().Contain(dto.TipoDocumentoNombre));
            cut.Find("tbody").TextContent.Should().NotContain(texto);
            cut.Find("tbody .req-nombre").Click();
            await cut.WaitForAssertionAsync(() => cut.Find("[role=dialog] [data-impedimento-subida]").TextContent.Trim().Should().Be(texto));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Si_se_puede_subir_o_ya_hay_otra_explicacion_la_ficha_no_anade_un_segundo_motivo()
    {
        var fila = NoAdmite(Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true), 2, "GeneralTec");

        var filas = await Adaptador(new MediadorDePrueba([
            fila,
            fila with { AdmiteSubida = true },
            fila with { OtroOriginalVigente = true },
            fila with { ProblemaTipoPropio = ProblemaTipoPropioTec.Falta },
            fila with { DocumentosVigentes = 1 },
        ])).ListarAsync();

        filas.Select(f => f.Impedimento).Should().Equal(ImpedimentoSubidaTec.VariosVigentes, null, null, null, null);
    }

    [Theory]
    [InlineData(EstadoDocumento.Vigente, null)]
    [InlineData(EstadoDocumento.Vencido, ImpedimentoSubidaTec.VariosVigentes)]
    public async Task Con_el_documento_validado_la_ficha_solo_da_un_motivo_si_queda_algo_que_entregar(
        EstadoDocumento estado, ImpedimentoSubidaTec? esperado)
    {
        var fila = NoAdmite(Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            estadoDocumento: estado, veredicto: Aceptado()), 2, "GeneralTec");

        var r = (await Adaptador(new MediadorDePrueba([fila])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.Validado);
        r.Impedimento.Should().Be(esperado);
    }

    [Fact]
    public async Task Con_el_Centro_de_baja_se_consulta_lo_entregado_y_no_queda_nada_por_gestionar()
    {
        var enviado = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true) with
        { AdmiteSubida = false, CentroEliminado = true };
        RequerimientoTecDto[] filas =
        [
            enviado,
            enviado with { Veredicto = RechazadoPor("No se lee") },
            enviado with { Veredicto = Aceptado(), EstadoDocumento = EstadoDocumento.Vencido },
        ];

        var vistas = await Adaptador(new MediadorDePrueba(filas)).ListarAsync();

        vistas.Select(v => v.Estado).Should().Equal(
            EstadoRequerimientoTec.Guardado, EstadoRequerimientoTec.Rechazado, EstadoRequerimientoTec.Validado);
        vistas.Should().OnlyContain(v => v.Impedimento == ImpedimentoSubidaTec.CentroEliminado
            && v.Accion == AccionRequerimientoTec.Ninguna && !PresentacionTenantTec.PorGestionar(v));
        vistas[1].Motivo.Should().Be("No se lee");
    }

    [Theory]
    [InlineData("es", "Este Centro ya no está activo: no tienes que entregar nada más. Lo que entregaste sigue aquí para consultarlo.")]
    [InlineData("ca-ES", "Aquest Centre ja no està actiu: no has de lliurar res més. El que vas lliurar continua aquí per consultar-ho.")]
    public async Task La_ficha_de_un_Centro_de_baja_solo_dice_que_ya_no_hay_que_entregar(string cultura, string texto)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true) with
            { AdmiteSubida = false, CentroEliminado = true };
            Services.AddSingleton<IMediator>(new MediadorDePrueba([dto]));
            Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
            Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

            var cut = PintarTodos();

            await cut.WaitForAssertionAsync(() => cut.Find("tbody tr").TextContent.Should().Contain(dto.TipoDocumentoNombre));
            cut.Find("tbody .req-nombre").Click();
            await cut.WaitForAssertionAsync(() => cut.Find("[role=dialog] [data-impedimento-subida]").TextContent.Trim().Should().Be(texto));
            cut.FindAll("[role=dialog] p[role=note]").Should().BeEmpty("no hay una lectura que esperar ni que arreglar");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task En_el_certificado_de_aptitud_el_motivo_es_el_mismo_con_cualquier_veredicto()
    {
        var fila = NoAdmite(Fila("Aptitud médica", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true), 2, "GeneralTec") with
        { EsAptitudMedica = true };

        var filas = await Adaptador(new MediadorDePrueba([fila, fila with { Veredicto = Aceptado() }, fila with { Veredicto = RechazadoPor(null) }])).ListarAsync();

        filas.Select(f => f.Impedimento).Should().HaveCount(3).And.OnlyContain(i => i == ImpedimentoSubidaTec.VariosVigentes);
    }

    [Theory]
    [InlineData("devuelto", true)]
    [InlineData("no es salud", false)]
    [InlineData("a la espera", false)]
    [InlineData("revisión por reingreso", false)]
    public async Task Un_certificado_de_aptitud_devuelto_dice_que_hay_que_corregir_las_fechas(string caso, bool avisa)
    {
        var fila = Fila("Aptitud médica", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: caso != "revisión por reingreso") with
        {
            EsAptitudMedica = caso != "no es salud",
            Veredicto = caso is "devuelto" or "no es salud" ? RechazadoPor(null) : null,
        };
        if (caso == "revisión por reingreso")
            fila = fila with { Estado = EstadoRequerimientoTecSinVeredicto.RechazadoPorReingreso };

        var r = (await Adaptador(new MediadorDePrueba([fila])).ListarAsync()).Should().ContainSingle().Subject;

        PresentacionTenantTec.CertificadoDevuelto(r).Should().Be(avisa);
        Render<DetalleRequerimiento>(p => p.Add(x => x.Requerimiento, r).Add(x => x.Visible, true))
            .FindAll("[data-certificado-devuelto]").Should().HaveCount(avisa ? 1 : 0);
    }

    [Fact]
    public async Task La_ruta_de_subida_no_abre_el_formulario_de_un_requerimiento_que_no_la_admite()
    {
        var fila = Fila("Entrega de EPI", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false)
            with
        { AdmiteSubida = false };
        Services.AddSingleton<IMediator>(new MediadorDePrueba([fila]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos(p => p.Add(x => x.RequerimientoId, fila.Id));
        await cut.WaitForAssertionAsync(() => cut.Find("tbody tr").TextContent.Should().Contain(fila.TipoDocumentoNombre));

        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Theory]
    [InlineData(EstadoDocumento.Vigente, VigenciaRequerimientoTec.Vigente)]
    [InlineData(EstadoDocumento.SinCaducidad, VigenciaRequerimientoTec.Vigente)]
    [InlineData(EstadoDocumento.Proximo, VigenciaRequerimientoTec.Proximo)]
    [InlineData(EstadoDocumento.Urgente, VigenciaRequerimientoTec.Urgente)]
    [InlineData(EstadoDocumento.EnTolerancia, VigenciaRequerimientoTec.VencidoEnTolerancia)]
    [InlineData(EstadoDocumento.SinConfirmar, VigenciaRequerimientoTec.SinVigencia)]
    public async Task Con_documento_vigente_propio_es_Pendiente_de_validar_con_su_vigencia_y_se_puede_subir_otro(
        EstadoDocumento estado, VigenciaRequerimientoTec vigencia)
    {
        var vence = new DateOnly(2027, 3, 4);
        var dto = Fila("Seguro de responsabilidad civil", SujetoRequerimientoTec.Empresa, "Montajes Moncayo S.L.", conDocumento: true,
            estadoDocumento: estado, vence: vence, capa: "ExigenciasClienteEmpresarial") with
        { PendienteDeValidacion = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()) };

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Estado.Should().Be(EstadoRequerimientoTec.PendienteDeValidar);
        r.Entidad.Should().Be(EntidadRequerimientoTec.Empresa);
        r.Vigencia.Should().Be(vigencia);
        r.Hasta.Should().Be(vence);
        r.Vigencias.Should().Be(1);
        r.Accion.Should().Be(AccionRequerimientoTec.SubirOtro);
        r.HayDocumento.Should().BeTrue();
        r.Niveles.Should().ContainSingle().Which.Nivel.Should().Be("Exigencias del Cliente");
    }

    private static RequerimientoTecDto PendienteDeValidar(bool aptitud = false) =>
        Fila(aptitud ? "Certificado de aptitud médica" : "Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara",
            conDocumento: true, vence: new DateOnly(2027, 3, 4)) with
        {
            EsAptitudMedica = aptitud,
            PendienteDeValidacion = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid())
            {
                Fechas = new(new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc), new DateOnly(2026, 12, 1)),
            },
        };

    /// <summary>
    /// La lectura no entrega el veredicto de salud: la aptitud que el Cliente ya aceptó y la que aún no ha validado llegan con la
    /// misma forma, y por vencer se ven y se cuentan igual en «Por gestionar».
    /// </summary>
    [Fact]
    public void Dos_aptitudes_a_la_espera_por_vencer_se_listan_y_se_cuentan_igual()
    {
        RequerimientoTecDto Aptitud(string trabajador) => PendienteDeValidar(aptitud: true) with
        {
            Id = Guid.NewGuid(),
            SujetoNombre = trabajador,
            EstadoDocumento = EstadoDocumento.Proximo,
        };
        Services.AddSingleton<IMediator>(new MediadorDePrueba([Aptitud("Ana"), Aptitud("Luis")])
        {
            Panorama = LecturaParaEntregaTec.Panorama(ContratoId, EstadoLecturaTenantTce.Lee),
        });
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = Render<Requerimientos>();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        cut.Find("[role=tab][aria-selected=true]").TextContent.Should().Contain("Por gestionar").And.Contain("2");
        cut.FindAll("tbody tr").Select(f => f.TextContent.Replace("Ana", "*").Replace("Luis", "*")).Distinct()
            .Should().ContainSingle("las dos filas solo difieren en de quién son");
    }

    [Theory]
    [InlineData("no admite la subida")]
    [InlineData("sin la referencia del original")]
    [InlineData("el Cliente no lo recibe")]
    public async Task Sin_poder_sustituirlo_un_documento_a_la_espera_no_ofrece_subir_otro(string caso)
    {
        var dto = PendienteDeValidar();
        dto = caso switch
        {
            "no admite la subida" => dto with { AdmiteSubida = false },
            "sin la referencia del original" => dto with { PendienteDeValidacion = null },
            _ => dto,
        };
        var lectura = caso == "el Cliente no lo recibe" ? EstadoLecturaTenantTce.RevocadaPorTi : EstadoLecturaTenantTce.Lee;
        var mediador = new MediadorDePrueba([dto]) { Panorama = LecturaParaEntregaTec.Panorama(ContratoId, lectura) };

        (await Adaptador(mediador).ListarAsync()).Should().ContainSingle().Which.Accion.Should().Be(AccionRequerimientoTec.Ninguna);
    }

    /// <summary>
    /// En el certificado de aptitud la fila no trae el veredicto: acción, textos y aviso son los de cualquier otro documento a la
    /// espera, así que no dan a entender si el Cliente ya lo ha validado.
    /// </summary>
    [Theory]
    [InlineData(false, "es")]
    [InlineData(true, "es")]
    [InlineData(false, "ca-ES")]
    [InlineData(true, "ca-ES")]
    public async Task Un_documento_a_la_espera_se_sustituye_desde_la_ficha_y_la_pagina_con_los_mismos_textos_en_todos_los_tipos(
        bool aptitud, string cultura)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var otro = cultura == "es" ? "Subir otro documento" : "Puja un altre document";

            var cut = PantallaCon(PendienteDeValidar(aptitud), EstadoLecturaTenantTce.Lee, subir: false);

            // La fila lleva «Gestionar», como todas, y por ahí se llega a la ficha que ofrece sustituirlo.
            var enLaFila = cut.FindAll("tbody .req-accion button").Should().ContainSingle().Subject;
            enLaFila.TextContent.Trim().Should().Be("Gestionar");
            enLaFila.ClassList.Should().NotContain(c => c.Contains("primario"), "no es algo que haya que hacer");
            var enElDetalle = cut.FindAll("[role=dialog] button").Where(b => b.TextContent.Trim() == otro).Should().ContainSingle().Subject;
            enElDetalle.ClassList.Should().NotContain(c => c.Contains("primario"));
            enElDetalle.Click();
            var navegacion = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
            navegacion.Uri.Should().EndWith("/subir");

            // El enlace de la vista rápida sigue funcionando. La gestión muestra la misma acción secundaria en la página.
            await cut.InvokeAsync(() => navegacion.NavigateTo("/inbound/requerimientos"));
            await cut.Find("tbody .req-accion button").ClickAsync(new MouseEventArgs());
            cut.WaitForAssertion(() => cut.Find("[data-subir-gestion]").TextContent.Trim().Should().Be(otro));
            cut.Find("[data-subir-gestion]").ClassList.Should().NotContain(c => c.Contains("primario"));
            cut.Find("[data-aviso-sustituye-pendiente]").Should().NotBeNull();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Theory]
    [InlineData(false, "es")]
    [InlineData(true, "es")]
    [InlineData(true, "ca-ES")]
    public void Al_sustituir_un_documento_a_la_espera_el_formulario_lo_avisa_sin_hablar_de_ninguno_validado(bool aptitud, string cultura)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(cultura);
        try
        {
            var cut = PantallaCon(PendienteDeValidar(aptitud), EstadoLecturaTenantTce.Lee, subir: true);

            cut.FindAll("[role=dialog] [data-aviso-sustituye-pendiente]").Should().ContainSingle().Which.TextContent.Should().Be(cultura == "es"
                ? "Ya hay un documento subido. Si subes otro, lo sustituye y tendrá que revisarlo cada Cliente que pida este documento."
                : "Ja hi ha un document pujat. Si en puges un altre, el substitueix i l'haurà de revisar cada Client que demani aquest document.");
            cut.FindAll("[role=dialog] [data-documento-sustituido]").Should().ContainSingle()
                .Which.TextContent.Should().Contain("02/12/2026").And.Contain("01/12/2026");
            cut.FindAll("[role=dialog] [data-aviso-sustitucion]").Should().BeEmpty();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public void Sin_ningun_documento_subido_el_formulario_no_avisa_de_que_sustituye_a_otro()
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false);

        var cut = PantallaCon(dto, EstadoLecturaTenantTce.Lee, subir: true);

        cut.FindAll("[role=dialog] [data-aviso-sustituye-pendiente]").Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "PorActividad", "Actividad")]
    [InlineData("es-ES", "PorRiesgo", "Riesgo")]
    [InlineData("es-ES", "DeCentro", "Centro")]
    [InlineData("es-ES", "ExigenciasClienteEmpresarial", "Exigencias del Cliente")]
    [InlineData("es-ES", "ExigenciaContrato", "Exigencia del contrato")]
    [InlineData("es-ES", "UnaCapaNueva", "Otro nivel")]
    [InlineData("ca-ES", "ExigenciaContrato", "Exigència del contracte")]
    [InlineData("ca-ES", "PorActividad", "Activitat")]
    [InlineData("ca-ES", "PorRiesgo", "Risc")]
    [InlineData("ca-ES", "DeCentro", "Centre")]
    [InlineData("ca-ES", "ExigenciasClienteEmpresarial", "Exigències del Client")]
    [InlineData("ca-ES", "UnaCapaNueva", "Un altre nivell")]
    public async Task Cada_capa_de_la_plantilla_sale_con_su_texto_y_nunca_con_el_valor_interno(string idioma, string capa, string texto)
    {
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(idioma);
            var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false, capa: capa);

            var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

            r.Niveles.Should().ContainSingle().Which.Nivel.Should().Be(texto).And.NotBe(capa);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Esta_disponible_y_un_fallo_de_la_lectura_sube_a_la_pantalla()
    {
        var adaptador = Adaptador(new MediadorDePrueba([], new InvalidOperationException("42501")));

        adaptador.Disponible.Should().BeTrue();
        await adaptador.Invoking(a => a.ListarAsync()).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task La_pantalla_con_el_adaptador_real_junta_los_Clientes_empresariales_sin_veredicto_en_lo_que_no_lo_tiene()
    {
        var mediador = new MediadorDePrueba(
        [
            Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false),
            Fila("Seguro de responsabilidad civil", SujetoRequerimientoTec.Empresa, "Montajes Moncayo S.L.", conDocumento: true) with
            {
                PendienteDeValidacion = new OriginalParaCorreccionTec(Guid.NewGuid(), Guid.NewGuid()),
            },
            Fila("Alta en la Seguridad Social", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false,
                cliente: "Frío Industrial Cierzo S.L."),
        ]);
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = Render<Requerimientos>();

        // «Por gestionar»: lo que falta por subir de los dos Clientes empresariales; lo pendiente de validar espera al Cliente.
        await cut.WaitForAssertionAsync(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        cut.Find("tbody").TextContent.Should().Contain("Logística Delta Sur S.A.").And.Contain("Frío Industrial Cierzo S.L.")
            .And.NotContain("Seguro de responsabilidad civil");
        mediador.Consultas.Should().Be(1);
        cut.Markup.Should().NotContain("Los requerimientos todavía no están disponibles");
        await cut.FindAll("[role=tab]")[1].ClickAsync(new MouseEventArgs());

        var filas = cut.FindAll("tbody tr");
        filas.Should().HaveCount(3);
        var pendiente = filas.Single(f => f.TextContent.Contains("Formación en altura"));
        pendiente.TextContent.Should().Contain("Pendiente de subir").And.Contain("Luis Gómez Ara").And.Contain("Planta Zaragoza Norte");
        var subido = filas.Single(f => f.TextContent.Contains("Seguro de responsabilidad civil"));
        subido.TextContent.Should().Contain("Pendiente de validar");
        cut.FindAll("tbody").Single().TextContent.Should().NotContain("Validado").And.NotContain("Rechazado").And.NotContain("Motivo");
        await subido.QuerySelector(".req-accion button")!.ClickAsync(new MouseEventArgs());
        await cut.WaitForAssertionAsync(() => cut.Find("[data-subir-gestion]").TextContent.Trim().Should().Be("Subir otro documento"));
    }

    [Fact]
    public async Task Un_requerimiento_que_cubre_varios_niveles_lleva_un_nivel_por_capa_en_su_orden()
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false,
            capas: ["PorActividad", "DeCentro", "ExigenciaContrato"]);

        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Should().ContainSingle().Subject;

        r.Id.Should().Be(dto.Id);
        r.Niveles.Select(n => n.Nivel).Should().Equal("Actividad", "Centro", "Exigencia del contrato");
    }

    [Fact]
    public async Task Gestion_pide_el_historial_del_contrato_y_el_requerimiento_solo_al_abrir_y_no_reutiliza_las_versiones()
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento: true);
        var mediador = new MediadorDePrueba([dto])
        {
            Versiones =
            [
                new(Guid.NewGuid(), Guid.NewGuid(), FechaVeredicto, new DateOnly(2026, 9, 8), new DateOnly(2027, 9, 8), null, true),
                new(Guid.NewGuid(), Guid.NewGuid(), FechaVeredicto.AddMonths(-1), new DateOnly(2026, 8, 8), null, FechaVeredicto, false),
            ],
        };
        Services.AddSingleton<IMediator>(mediador);
        var fila = (await Adaptador(mediador).ListarAsync()).Single();
        var cut = Render<DetalleRequerimiento>(p => p.Add(x => x.Requerimiento, fila)
            .Add(x => x.EnPagina, true).Add(x => x.Visible, true));

        mediador.ConsultasHistorial.Should().BeEmpty();
        await cut.Find(".det-criterio [data-ver-historial]").ClickAsync(new MouseEventArgs());
        mediador.ConsultasHistorial.Should().ContainSingle().Which.Should().Be(new ObtenerHistorialDocumentalTecQuery(ContratoId, dto.Id));
        var versiones = cut.FindAll(".versiones-propias li");
        versiones.Should().HaveCount(2);
        versiones[0].TextContent.Should().Contain("08/09/2026").And.Contain("08/09/2027");
        versiones[1].TextContent.Should().Contain("Registro sin archivo").And.Contain("Sustituido");
        cut.FindAll(".versiones-propias a, iframe").Should().BeEmpty();
        foreach (var version in mediador.Versiones!)
            cut.Markup.Should().NotContain(version.DocumentoId.ToString()).And.NotContain(version.Version.ToString());

        await cut.Find("[data-ver-historial]").ClickAsync(new MouseEventArgs());
        cut.FindAll(".versiones-propias").Should().BeEmpty();
        mediador.Versiones = [];
        await cut.Find("[data-ver-historial]").ClickAsync(new MouseEventArgs());
        mediador.ConsultasHistorial.Should().HaveCount(2);
        cut.Find(".det-criterio [role=status]").TextContent.Should().Contain("No hay versiones disponibles");
        cut.Markup.Should().NotContain("08/09/2026");

        await cut.Find("[data-ver-historial]").ClickAsync(new MouseEventArgs());
        mediador.Versiones = null;
        await cut.Find("[data-ver-historial]").ClickAsync(new MouseEventArgs());
        mediador.ConsultasHistorial.Should().HaveCount(3);
        cut.Find(".det-criterio [role=status]").TextContent.Should().Contain("No se han podido cargar los datos");
        cut.FindAll(".versiones-propias").Should().BeEmpty();

        cut.Render(p => p.Add(x => x.Requerimiento, fila with { DocumentoQueCubre = "Equivalente" })
            .Add(x => x.EnPagina, true).Add(x => x.Visible, true));
        cut.FindAll("[data-ver-historial], .versiones-propias").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cambiar_el_contrato_o_el_requerimiento_retira_las_versiones_hasta_otra_apertura(bool cambiaContrato)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento: true);
        var mediador = new MediadorDePrueba([dto])
        {
            Versiones = [new(Guid.NewGuid(), Guid.NewGuid(), FechaVeredicto, new DateOnly(2026, 9, 8), null, null, true)],
        };
        Services.AddSingleton<IMediator>(mediador);
        var fila = (await Adaptador(mediador).ListarAsync()).Single();
        var cut = Render<DetalleRequerimiento>(p => p.Add(x => x.Requerimiento, fila)
            .Add(x => x.EnPagina, true).Add(x => x.Visible, true));
        await cut.Find("[data-ver-historial]").ClickAsync(new MouseEventArgs());
        cut.Find(".versiones-propias").TextContent.Should().Contain("08/09/2026");

        var otra = cambiaContrato ? fila with { ContratoAccesoId = Guid.NewGuid() } : fila with { Id = Guid.NewGuid() };
        mediador.Versiones = [];
        cut.Render(p => p.Add(x => x.Requerimiento, otra).Add(x => x.EnPagina, true).Add(x => x.Visible, true));
        cut.FindAll(".versiones-propias").Should().BeEmpty();
        mediador.ConsultasHistorial.Should().ContainSingle();
        await cut.Find("[data-ver-historial]").ClickAsync(new MouseEventArgs());
        mediador.ConsultasHistorial.Should().Equal(
            new ObtenerHistorialDocumentalTecQuery(ContratoId, dto.Id),
            new ObtenerHistorialDocumentalTecQuery(otra.ContratoAccesoId, otra.Id));
        cut.Find(".det-criterio [role=status]").TextContent.Should().Contain("No hay versiones disponibles");
    }

    [Fact]
    public async Task Al_validar_el_sustituto_sin_versiones_el_detalle_oculta_el_historial_del_rechazado()
    {
        var original = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento: true,
            veredicto: RechazadoPor("Falta la firma."));
        var rechazado = (await Adaptador(new MediadorDePrueba([original])).ListarAsync()).Single();
        var cut = Render<DetalleRequerimiento>(p => p.Add(x => x.Requerimiento, rechazado).Add(x => x.Visible, true));
        cut.Find(".det-historial li").TextContent.Should().Contain("Falta la firma.");

        var sustituto = original with { Veredicto = Aceptado() with { DocumentoOrigenId = Guid.NewGuid() } };
        var validado = (await Adaptador(new MediadorDePrueba([sustituto])).ListarAsync()).Single();
        cut.Render(p => p.Add(x => x.Requerimiento, validado).Add(x => x.Visible, true));

        cut.Find("[role=dialog] .estado-fila").TextContent.Should().Contain("Validado");
        cut.Find("[role=dialog]").TextContent.Should().Contain("Último documento")
            .And.NotContainAny("Historial", "Sin documentos anteriores", "Falta la firma.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_detalle_sin_versiones_solo_indica_que_no_hay_anteriores_si_no_se_ha_subido_documento(bool conDocumento)
    {
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Ana", conDocumento);
        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Single();
        var cut = Render<DetalleRequerimiento>(p => p.Add(x => x.Requerimiento, r).Add(x => x.Visible, true));

        var texto = cut.Find("[role=dialog]").TextContent;
        if (conDocumento)
            texto.Should().Contain("Pendiente de validar").And.NotContainAny("Historial", "Sin documentos anteriores");
        else
            texto.Should().Contain("Todavía no has subido ningún documento.").And.Contain("Sin documentos anteriores.");
    }

    [Fact]
    public async Task El_detalle_muestra_la_fecha_global_y_el_historial_sin_boton_Ver()
    {
        var vence = new DateOnly(2027, 3, 4);
        var dto = Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: true,
            vence: vence, capas: ["PorActividad", "DeCentro"], veredicto: RechazadoPor("Falta la firma."));
        var r = (await Adaptador(new MediadorDePrueba([dto])).ListarAsync()).Single();

        var cut = Render<DetalleRequerimiento>(p => p.Add(x => x.Requerimiento, r).Add(x => x.Visible, true));

        cut.Find("[role=dialog] .estado-fila").TextContent.Should().Contain(PresentacionTenantTec.Fecha(vence));
        var niveles = cut.FindAll(".det-niveles li").Select(n => n.TextContent.Trim());
        niveles.Should().Equal("Actividad", "Centro");
        cut.Find(".det-historial li").TextContent.Should().Contain("Falta la firma.");
        cut.FindAll(".det-historial button").Should().BeEmpty();
    }

    [Fact]
    public void La_pantalla_ensena_una_sola_fila_por_tipo_con_los_niveles_que_cubre_y_sin_textos_internos()
    {
        // Clave por tipo (2026-12-03): el mismo documento pedido por dos niveles sale una vez, con los textos que la pantalla
        // ya tenía para «Cubre N niveles»; nada nuevo, y nunca los nombres internos del modelo.
        var mediador = new MediadorDePrueba(
        [
            Fila("Formación en altura", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false,
                capas: ["PorActividad", "DeCentro"]),
            Fila("Alta en la Seguridad Social", SujetoRequerimientoTec.Trabajador, "Luis Gómez Ara", conDocumento: false),
        ]);
        Services.AddSingleton<IMediator>(mediador);
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        var cut = PintarTodos();

        cut.WaitForAssertion(() => cut.FindAll("tbody tr").Should().HaveCount(2));
        var fusionada = cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Formación en altura"));
        fusionada.TextContent.Should().Contain("Cubre 2 niveles: Actividad, Centro");
        cut.FindAll("tbody tr").Single(f => f.TextContent.Contains("Alta en la Seguridad Social"))
            .TextContent.Should().NotContain("Cubre");

        fusionada.QuerySelector("button.req-nombre")!.Click();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("Se pide una sola vez: un documento cubre los 2 niveles."));
        var texto = string.Concat(cut.Nodes.Select(n => n.TextContent));
        texto.Should().NotContainAny("Tenant", "TEC", "TCE", "Inbound", "PorActividad", "DeCentro", "GeneralTec");
    }

    [Fact]
    public void La_pantalla_sin_requerimientos_dice_que_no_tienes_ninguno()
    {
        Services.AddSingleton<IMediator>(new MediadorDePrueba([]));
        Services.AddScoped<IRequerimientosTenantTec, RequerimientosTenantTecConBackend>();
        Services.AddScoped<ISubidaDocumentoTenantTec, SubidaDocumentoTenantTecSinBackend>();

        // Sin requerimientos no hay vistas que ofrecer: la pantalla solo dice que no hay ninguno.
        var cut = Render<Requerimientos>();

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("No tienes requerimientos"));
        cut.FindAll("table").Should().BeEmpty();
    }
}
