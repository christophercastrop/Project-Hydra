using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Configuracion.Components;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class AjustesContratoPantallaTests : BunitContext
{
    private static readonly DateOnly Hoy = new(2026, 11, 17);
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly MediadorFalso _mediador = new();
    private readonly RequisitoNoAplicaContratoDto _fila = new(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro,
        Guid.NewGuid(), "Permiso de acceso", EntidadRequisito.Empresa, OrigenRequisito.Convenio, NivelExigencia.N2, true, true, [])
    {
        ModoPlantilla = ModoVigenciaRequisito.Fija, MesesPlantilla = 12,
        NivelHoy = new NivelContratoDto([new VigenciaNivel(ModoVigenciaRequisito.Fija, 12)], 0, true, 1, true),
    };

    public AjustesContratoPantallaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddScoped<ToastService>();
        Services.AddScoped<IMediator>(_ => _mediador);
        this.ConRolDeEscritura();
    }

    private static AjusteContratoDto Ajuste(DateOnly desde) => new(Guid.NewGuid(), Guid.NewGuid(), desde, null,
        "Revisión semestral", new ValoresModificadosRequisito(ModoVigenciaRequisito.Fija, 6, null, false), null);

    private RequisitosNoAplicaContratoDto Lectura(params AjusteContratoDto[] ajustes) =>
        new(_contrato, false, Hoy, [_fila with { Ajustes = ajustes }]) { FechaInicio = Hoy.AddMonths(-1) };

    private IRenderedComponent<PanelRequerimientosContrato> Panel(RequisitosNoAplicaContratoDto datos)
    {
        _mediador.Datos = datos;
        return Render<PanelRequerimientosContrato>(p => p.Add(c => c.ContratoId, _contrato));
    }

    private static Task GuardarAsync(IRenderedComponent<PanelRequerimientosContrato> panel) =>
        panel.InvokeAsync(() => panel.FindComponent<DrawerFormulario>().Instance.OnGuardar.InvokeAsync());

    private static Task ConfirmarAsync(IRenderedComponent<PanelRequerimientosContrato> panel) =>
        panel.InvokeAsync(() => panel.FindComponent<ModalFormulario>().Instance.OnGuardar.InvokeAsync());

    [Fact]
    public void Sin_resultado_conjunto_el_bloqueo_se_atribuye_solo_al_nivel_visible()
    {
        var nivel = _fila.NivelHoy! with { BloqueaAcceso = false, CubreNiveles = null, BloqueaAccesoConjunto = null };
        var panel = Panel(Lectura() with { Requisitos = [_fila with { NivelHoy = nivel }] });

        panel.Find("[data-pieza=nivel-hoy]").TextContent.Should().Contain("En este nivel").And.Contain("No bloquea el acceso");
        panel.Find("tbody").TextContent.Should().NotContain("En conjunto");
    }

    [Fact]
    public void Si_el_pais_excluye_el_requisito_se_indica_el_motivo_y_solo_se_retira_la_creacion_del_ajuste()
    {
        var panel = Panel(Lectura() with { Requisitos = [_fila with { NivelHoy = null, ExcluidoPorPais = true }] });
        var fila = panel.Find("[data-requisito]");
        fila.TextContent.Should().Contain("por el país de la empresa contratista").And.NotContain("No exigido en este contrato");
        panel.FindAll("[data-accion=crear-ajuste]").Should().BeEmpty();
        panel.FindAll("[data-accion=marcar]").Should().ContainSingle();
    }

    [Fact]
    public void Las_acciones_identifican_el_requisito_y_el_inicio_del_ajuste_cuando_ya_existe()
    {
        var panel = Panel(Lectura(Ajuste(Hoy.AddDays(1))));
        panel.Find("[data-accion=crear-ajuste]").GetAttribute("aria-label").Should().Contain(_fila.TipoDocumentoNombre);
        foreach (var accion in new[] { "cambiar", "acabar", "anular" })
        {
            var boton = panel.Find($"[data-accion={accion}-ajuste]");
            boton.GetAttribute("aria-label").Should().Contain(boton.TextContent.Trim()).And.Contain(_fila.TipoDocumentoNombre)
                .And.Contain("18/11/2026");
        }
    }

    [Fact]
    public async Task Un_segundo_guardado_mientras_el_primero_espera_no_envia_otro_comando()
    {
        var pendiente = new TaskCompletionSource<Result<Guid>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.Alta = pendiente.Task;
        var panel = Panel(Lectura());
        panel.Find("[data-accion=crear-ajuste]").Click();
        panel.FindAll("select").Last().Change("no");
        panel.Find("textarea").Input("Solo aviso");

        var primero = GuardarAsync(panel);
        try
        {
            panel.WaitForAssertion(() => panel.FindComponent<DrawerFormulario>().Instance.Guardando.Should().BeTrue());
            _mediador.Alta = null;
            await GuardarAsync(panel);
            _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Should().ContainSingle();
        }
        finally
        {
            pendiente.SetResult(Result.Exito(Guid.NewGuid()));
            await primero;
        }
        panel.FindAll("textarea").Should().BeEmpty();
    }

    [Fact]
    public async Task La_pantalla_impide_quitar_el_bloqueo_de_un_N1_pero_admite_acortar_su_vigencia()
    {
        var legal = _fila with { Origen = OrigenRequisito.LegalN1, NivelOrigen = NivelExigencia.N1, AdmiteNoAplica = false };
        var panel = Panel(Lectura() with { Requisitos = [legal] });
        panel.Find("[data-accion=crear-ajuste]").Click();
        panel.FindAll("select").Last().Change("no");
        panel.Find("textarea").Input("Revisión legal");
        panel.FindComponent<DrawerFormulario>().Instance.MotivoGuardarDeshabilitado.Should().Contain("requisito legal");
        await GuardarAsync(panel);
        _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Should().BeEmpty();

        panel.FindAll("select").Last().Change("");
        panel.FindAll("select").First().Change(nameof(ModoVigenciaRequisito.Fija));
        panel.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Meses de vigencia").Find("input").Input("6");
        await GuardarAsync(panel);
        _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Single().Valores!.VigenciaMeses.Should().Be(6);
    }

    [Fact]
    public void Si_el_contrato_termina_hoy_el_ajuste_sigue_vigente_pero_no_se_puede_sustituir_manana()
    {
        var panel = Panel(Lectura(Ajuste(Hoy.AddDays(-1))) with { FechaFin = Hoy });
        panel.Find("[data-ajuste]").TextContent.Should().Contain("Ajuste vigente");
        panel.FindAll("[data-accion=cambiar-ajuste]").Should().BeEmpty();
        panel.FindAll("[data-accion=acabar-ajuste]").Should().ContainSingle();
    }

    [Fact]
    public async Task Los_errores_corregibles_conservan_el_motivo_y_muestran_el_mensaje_del_dominio()
    {
        var panel = Panel(Lectura());
        panel.Find("[data-accion=crear-ajuste]").Click();
        panel.FindAll("select").Last().Change("no");
        panel.Find("textarea").Input("Solo aviso");
        foreach (var error in new[] { AjusteRequisitoContratoErrores.DiaCambiado,
            ContratoAccesoErrores.TransicionNoPermitida("El contrato ya no admite el cambio."),
            AjusteRequisitoContratoErrores.Invalido("El inicio está fuera del contrato.") })
        {
            _mediador.Alta = Task.FromResult(Result.Fallo<Guid>(error));
            await GuardarAsync(panel);
            panel.FindComponent<DrawerFormulario>().Instance.MensajeError.Should().Be(error.Mensaje);
            panel.FindComponent<CampoTextarea>().Instance.Valor.Should().Be("Solo aviso");
        }
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle();
    }

    [Fact]
    public async Task Un_fin_sin_cambios_deja_el_dialogo_abierto_para_elegir_otro_dia()
    {
        var panel = Panel(Lectura(Ajuste(Hoy)));
        panel.Find("[data-accion=acabar-ajuste]").Click();
        _mediador.ErrorAlAcabar = AjusteRequisitoContratoErrores.SinCambios;
        await ConfirmarAsync(panel);
        panel.FindComponent<ModalFormulario>().Instance.MensajeError.Should().Be(AjusteRequisitoContratoErrores.SinCambios.Mensaje);
        panel.FindComponent<CampoFecha>().Instance.Valor.Should().Be(Hoy);
    }

    [Fact]
    public async Task El_alta_rechaza_un_inicio_anterior_al_contrato_y_al_guardar_pinta_el_nivel_releido()
    {
        var inicio = Hoy.AddDays(3);
        var panel = Panel(Lectura() with { FechaInicio = inicio });
        panel.Find("[data-accion=crear-ajuste]").Click();
        panel.FindAll("select").Last().Change("no");
        panel.Find("textarea").Input("Solo aviso");
        var fecha = panel.FindComponents<CampoFecha>().First();
        fecha.Instance.Minimo.Should().Be(inicio);
        await panel.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync(Hoy));
        await GuardarAsync(panel);
        _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Should().BeEmpty();

        await panel.InvokeAsync(() => fecha.Instance.ValorChanged.InvokeAsync(inicio));
        _mediador.Datos = Lectura() with
        {
            Hoy = inicio, FechaInicio = inicio,
            Requisitos = [_fila with { NivelHoy = new NivelContratoDto([new VigenciaNivel(ModoVigenciaRequisito.Fija, 12)], 0, false, 2, true) }],
        };
        await GuardarAsync(panel);
        _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Single().Should().Be(
            new CrearAjusteRequisitoContratoCommand(_contrato, _fila.RequisitoId,
                new ValoresModificadosRequisito(null, null, null, false), null, null, "Solo aviso", inicio, null));
        panel.Find("[data-pieza=nivel-hoy]").TextContent.Should().Contain("No bloquea el acceso");
        panel.Markup.Should().Contain("2 niveles").And.Contain("Bloquea el acceso");
    }

    [Fact]
    public async Task El_cambio_vigente_envia_la_version_leida_y_desde_manana_un_conflicto_obliga_a_reabrir()
    {
        var anterior = Ajuste(Hoy);
        var vigente = anterior with { Version = Guid.NewGuid(), Motivo = "Otro motivo" };
        var panel = Panel(Lectura(anterior));
        panel.FindAll("[data-accion=anular-ajuste]").Should().BeEmpty();
        panel.Find("[data-accion=cambiar-ajuste]").Click();
        panel.Find("textarea").Input("Cambio de condiciones");
        _mediador.Datos = Lectura(vigente);
        await GuardarAsync(panel);

        _mediador.Enviados.OfType<CambiarAjusteRequisitoContratoCommand>().Single().Should().Be(
            new CambiarAjusteRequisitoContratoCommand(anterior.AjusteId, anterior.Valores, null, "Cambio de condiciones",
                Hoy.AddDays(1), null, anterior.Version));
        panel.Find("[role=alert]").TextContent.Should().Contain("Otra persona ha cambiado el ajuste");
        panel.FindAll("textarea").Should().BeEmpty();
        panel.Find("[data-accion=cambiar-ajuste]").Click();
        panel.Find("textarea").Input("Cambio revisado");
        await GuardarAsync(panel);
        _mediador.Enviados.OfType<CambiarAjusteRequisitoContratoCommand>().Last().Version.Should().Be(vigente.Version);
    }

    [Fact]
    public async Task Al_mover_un_ajuste_futuro_se_respeta_el_inicio_del_contrato_y_quitar_el_fin_es_explicito()
    {
        var inicio = Hoy.AddDays(4);
        var futuro = Ajuste(Hoy.AddDays(8)) with { VigenteHasta = Hoy.AddDays(10) };
        var panel = Panel(Lectura(futuro) with { FechaInicio = inicio });
        panel.Find("[data-accion=cambiar-ajuste]").Click();
        var campos = panel.FindComponents<CampoFecha>();
        await panel.InvokeAsync(() => campos.First().Instance.ValorChanged.InvokeAsync(inicio.AddDays(-1)));
        await GuardarAsync(panel);
        _mediador.Enviados.OfType<CambiarAjusteRequisitoContratoCommand>().Should().BeEmpty();

        await panel.InvokeAsync(() => campos.First().Instance.ValorChanged.InvokeAsync(inicio));
        await panel.InvokeAsync(() => campos.Last().Instance.ValorChanged.InvokeAsync(null));
        await GuardarAsync(panel);
        _mediador.Enviados.OfType<CambiarAjusteRequisitoContratoCommand>().Single().Should().Be(
            new CambiarAjusteRequisitoContratoCommand(futuro.AjusteId, futuro.Valores, null, futuro.Motivo,
                inicio, null, futuro.Version, QuitarFin: true));
    }

    [Fact]
    public async Task Acabar_hoy_envia_la_version_y_mantiene_el_ajuste_visible_hasta_el_fin_del_dia()
    {
        var actual = Ajuste(Hoy.AddDays(-3));
        var panel = Panel(Lectura(actual));
        panel.Find("[data-accion=acabar-ajuste]").Click();
        _mediador.Datos = Lectura(actual with { VigenteHasta = Hoy });
        await ConfirmarAsync(panel);

        _mediador.Enviados.OfType<AcabarAjusteRequisitoContratoCommand>().Single().Should().Be(
            new AcabarAjusteRequisitoContratoCommand(actual.AjusteId, Hoy, actual.Version));
        panel.Find("[data-ajuste]").TextContent.Should().Contain("hasta el 17/11/2026");
        panel.FindAll("[data-accion=cambiar-ajuste]").Should().BeEmpty();
    }

    [Fact]
    public async Task Anular_el_futuro_exige_motivo_envia_su_version_y_lo_quita_al_releer()
    {
        var futuro = Ajuste(Hoy.AddDays(5));
        var panel = Panel(Lectura(futuro));
        panel.Find("[data-accion=anular-ajuste]").Click();
        await ConfirmarAsync(panel);
        _mediador.Enviados.OfType<AnularAjusteRequisitoContratoCommand>().Should().BeEmpty();
        panel.Find("textarea").Input("Ya no hace falta");
        _mediador.Datos = Lectura();
        await ConfirmarAsync(panel);

        _mediador.Enviados.OfType<AnularAjusteRequisitoContratoCommand>().Single().Should().Be(
            new AnularAjusteRequisitoContratoCommand(futuro.AjusteId, "Ya no hace falta", futuro.Version));
        panel.FindAll("[data-ajuste]").Should().BeEmpty();
    }

    [Fact]
    public async Task Se_puede_incluir_un_tipo_sin_plantilla_y_su_nivel_no_ofrece_No_aplica()
    {
        var tipo = _mediador.Tipo;
        var panel = Panel(Lectura() with { Requisitos = [] });
        panel.Find("[data-accion=incluir-requisito]").Click();
        panel.FindAll("select").First().Change(tipo.Id.ToString());
        panel.FindAll("textarea").Last().Input("Exigencia local");
        var atributos = new AtributosInclusionRequisito(ModoVigenciaRequisito.LaPoneElDocumento, null, null, false,
            CaeManager.Domain.Trabajadores.TiposContratacion.Todos, false, null, AmbitoDocumentoRequisito.GeneralTec);
        var incluido = new InclusionContratoDto(tipo.Id, tipo.Nombre, EntidadRequisito.Empresa,
            new AjusteContratoDto(Guid.NewGuid(), Guid.NewGuid(), Hoy, null, "Exigencia local", null, atributos));
        _mediador.Datos = _mediador.Datos with { Inclusiones = [incluido] };
        await GuardarAsync(panel);

        var enviado = _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Single();
        enviado.TipoDocumentoId.Should().Be(tipo.Id);
        enviado.RequisitoId.Should().BeNull();
        enviado.Atributos.Should().Be(atributos);
        panel.Find("tbody").TextContent.Should().Contain(tipo.Nombre);
        panel.Find("[data-accion=cambiar-ajuste]").GetAttribute("aria-label").Should().Contain(tipo.Nombre);
        panel.FindAll("[data-accion=marcar]").Should().BeEmpty();
    }

    [Fact]
    public void Sin_gestion_se_lee_el_ajuste_pero_no_se_ofrecen_acciones()
    {
        _mediador.Gestionable = false;
        var panel = Panel(Lectura(Ajuste(Hoy.AddDays(1))));
        panel.Find("[data-ajuste]").TextContent.Should().Contain("Revisión semestral");
        panel.FindAll("button[data-accion]").Should().BeEmpty();
    }

    private sealed class MediadorFalso : IMediator
    {
        public RequisitosNoAplicaContratoDto Datos { get; set; } = default!;
        public bool Gestionable { get; set; } = true;
        public Task<Result<Guid>>? Alta { get; set; }
        public Error? ErrorAlAcabar { get; set; }
        public List<object> Enviados { get; } = [];
        public TipoDocumentoListaDto Tipo { get; } = new(Guid.NewGuid(), "Seguro de responsabilidad civil", null, false, 1,
            AmbitoAplicacion.Empresa, default, default, null, null, null, null, false, false, false, default, []);

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (request is CrearAjusteRequisitoContratoCommand && Alta is { } alta)
                return (Task<TResponse>)(object)alta;
            object? respuesta = request switch
            {
                ObtenerRequisitosNoAplicaContratoQuery => Datos,
                ObtenerRespaldosNoAplicaContratoQuery => Gestionable ? Array.Empty<RespaldoNoAplicaDto>() : null,
                ObtenerTiposDocumentoQuery { ParaAltaNueva: true } => new[] { Tipo },
                CambiarAjusteRequisitoContratoCommand c when c.Version != Datos.Requisitos.Single().Ajustes.Single().Version =>
                    Result.Fallo<Guid>(ConcurrenciaOptimista.Conflicto("este ajuste")),
                CrearAjusteRequisitoContratoCommand or CambiarAjusteRequisitoContratoCommand => Result.Exito(Guid.NewGuid()),
                AcabarAjusteRequisitoContratoCommand when ErrorAlAcabar is { } error => Result.Fallo(error),
                AcabarAjusteRequisitoContratoCommand or AnularAjusteRequisitoContratoCommand => Result.Exito(),
                _ => throw new InvalidOperationException($"Petición inesperada: {request.GetType().Name}"),
            };
            return Task.FromResult((TResponse)respuesta!);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
