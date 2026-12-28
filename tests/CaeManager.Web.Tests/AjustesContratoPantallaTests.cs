using System.Globalization;
using Bunit;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRequisitosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerRespaldosNoAplicaContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.Configuracion.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CaeManager.Web.Tests;

public class AjustesContratoPantallaTests : BunitContext
{
    private static readonly DateOnly Hoy = new(2026, 11, 17);
    private readonly RelojDeAjustes _reloj = new();
    private readonly Guid _contrato = Guid.NewGuid();
    private readonly MediadorFalso _mediador = new();
    private readonly RequisitoNoAplicaContratoDto _fila = new(Guid.NewGuid(), Guid.NewGuid(), TipoPlantillaRequisitos.DeCentro,
        Guid.NewGuid(), "Permiso de acceso", EntidadRequisito.Empresa, TiposContratacion.Todos, OrigenRequisito.Convenio,
        NivelExigencia.N2, true, true, [])
    {
        ModoPlantilla = ModoVigenciaRequisito.Fija,
        MesesPlantilla = 12,
        NivelHoy = new NivelContratoDto([new VigenciaNivel(ModoVigenciaRequisito.Fija, 12)], 0, true, 1, true),
    };

    public AjustesContratoPantallaTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddLocalization();
        Services.AddSingleton<TimeProvider>(_reloj);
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

    [Theory]
    [InlineData("es-ES", "En este nivel no se exige por el país de la empresa contratista")]
    [InlineData("ca-ES", "En aquest nivell no s’exigeix pel país de l’empresa contractista")]
    public void Si_el_pais_excluye_el_requisito_se_indica_el_motivo_solo_para_este_nivel(string idioma, string motivo)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var panel = Panel(Lectura() with { Requisitos = [_fila with { NivelHoy = null, ExcluidoPorPais = true }] });
            panel.Find("[data-requisito]").TextContent.Should().Contain(motivo).And.NotContain("No exigido en este contrato");
            panel.FindAll("[data-accion=crear-ajuste]").Should().BeEmpty();
            panel.FindAll("[data-accion=marcar]").Should().ContainSingle();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData("es-ES", "Días de tolerancia: 1")]
    [InlineData("ca-ES", "Dies de tolerància: 1")]
    public void Un_dia_de_tolerancia_se_indica_en_el_nivel_el_ajuste_y_la_plantilla(string idioma, string texto)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var ajuste = Ajuste(Hoy) with { Valores = new ValoresModificadosRequisito(null, null, 1, null) };
            var fila = _fila with { NivelHoy = _fila.NivelHoy! with { ToleranciaDias = 1 }, ToleranciaPlantilla = 1, Ajustes = [ajuste] };
            var panel = Panel(Lectura() with { Requisitos = [fila] });

            panel.Find("[data-pieza=nivel-hoy]").TextContent.Should().Contain(texto);
            panel.Find("[data-ajuste]").TextContent.Should().Contain(texto);
            panel.Find("[data-accion=cambiar-ajuste]").Click();
            panel.FindComponent<DrawerFormulario>().Find("p.inbound-secundario").TextContent.Should().Contain(texto);
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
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

    [Theory]
    [InlineData(null, "Permiso de acceso")]
    [InlineData("Montaje", "Permiso de acceso · Montaje")]
    public void El_formulario_del_ajuste_dice_de_que_Actividad_es_la_fila(string? nombre, string subtitulo)
    {
        var panel = Panel(Lectura() with { Requisitos = [_fila with { Capa = TipoPlantillaRequisitos.PorActividad, CapaNombre = nombre }] });

        panel.Find("[data-accion=crear-ajuste]").Click();

        panel.FindComponent<DrawerFormulario>().Instance.Subtitulo.Should().Be(subtitulo);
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
        var meses = panel.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Meses de vigencia");
        await meses.Find("input").InputAsync(new ChangeEventArgs { Value = "6" });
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

    [Theory]
    [InlineData("es-ES", "Revisa las fechas del ajuste, la vigencia del documento y los días de tolerancia.")]
    [InlineData("ca-ES", "Revisa les dates de l’ajust, la vigència del document i els dies de tolerància.")]
    public async Task Los_errores_corregibles_conservan_el_motivo_y_no_muestran_el_mensaje_del_dominio(string idioma, string aviso)
    {
        var tipo = new TipoDocumento("Seguro", 12, true, 1, AmbitoAplicacion.Empresa);
        tipo.EstablecerGrupo(GrupoTipoDocumento.SegurosYMutua);
        AjusteRequisitoContrato Incluir(int? dias, DateOnly? fin) => AjusteRequisitoContrato.Incluir(
            _contrato, tipo, Atributos(dias), "Solo aviso", Guid.NewGuid(), Hoy.AddDays(-2), fin, Hoy);
        var tolerancia = Assert.Throws<InvalidOperationException>(() => Incluir(1, null));
        var fecha = Assert.Throws<ArgumentException>(() => Incluir(null, Hoy.AddDays(-1)));
        tolerancia.Message.Should().Contain("R-6");
        fecha.Message.Should().Contain("D-23").And.Contain("vigenteHasta");

        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var panel = Panel(Lectura());
            panel.Find("[data-accion=crear-ajuste]").Click();
            panel.FindAll("select").Last().Change("no");
            panel.Find("textarea").Input("Solo aviso");
            foreach (var mensaje in new[] { tolerancia.Message, fecha.Message })
            {
                _mediador.Alta = Task.FromResult(Result.Fallo<Guid>(AjusteRequisitoContratoErrores.Invalido(mensaje)));
                await GuardarAsync(panel);
                var texto = panel.FindComponent<DrawerFormulario>().Find("[role=alert]").TextContent;
                texto.Should().Contain(aviso).And.NotContain(mensaje);
                panel.Markup.Should().NotContain("Parameter").And.NotContain("vigenteHasta").And.NotContain("R-6").And.NotContain("D-23");
                panel.FindComponent<CampoTextarea>().Instance.Valor.Should().Be("Solo aviso");
            }
            _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Should().HaveCount(2);
            _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task El_cambio_de_dia_antes_o_durante_el_guardado_obliga_a_reabrir_con_las_fechas_actuales(bool antes)
    {
        var panel = Panel(Lectura(Ajuste(Hoy)));
        panel.Find("[data-accion=cambiar-ajuste]").Click();
        panel.Find("textarea").Input("Cambio de condiciones");
        var manana = Hoy.AddDays(1);
        _mediador.Datos = _mediador.Datos with { Hoy = manana };
        if (antes) _reloj.Dia = manana;
        else _mediador.ErrorAlCambiar = AjusteRequisitoContratoErrores.DiaCambiado;
        await GuardarAsync(panel);

        _mediador.Enviados.OfType<CambiarAjusteRequisitoContratoCommand>().Should().HaveCount(antes ? 0 : 1);
        panel.Find("[role=alert]").TextContent.Should().Contain("Ha cambiado el día").And.Contain("Vuelve a abrirlo");
        panel.FindAll("textarea").Should().BeEmpty();
        panel.Find("[data-accion=cambiar-ajuste]").Click();
        panel.FindComponent<CampoFecha>().Instance.Minimo.Should().Be(manana.AddDays(1));
    }

    [Fact]
    public async Task Al_cerrarse_el_contrato_se_relee_y_no_se_ofrece_otro_guardado()
    {
        var panel = Panel(Lectura());
        panel.Find("[data-accion=crear-ajuste]").Click();
        panel.FindAll("select").Last().Change("no");
        panel.Find("textarea").Input("Solo aviso");
        _mediador.Datos = Lectura() with { ContratoCerrado = true };
        _mediador.Alta = Task.FromResult(Result.Fallo<Guid>(ContratoAccesoErrores.TransicionNoPermitida(
            "Un contrato de acceso en estado Finalizado no se puede cambiar en sus requisitos ni en sus Actividades.")));
        await GuardarAsync(panel);

        panel.Find("[role=alert]").TextContent.Should().Be("El contrato se ha cerrado y ya no admite este cambio.");
        panel.FindAll("textarea, [data-accion=crear-ajuste], [data-accion=incluir-requisito]").Should().BeEmpty();
    }

    [Fact]
    public async Task Sin_confirmacion_y_con_el_contrato_ya_cerrado_se_conserva_la_advertencia()
    {
        var panel = Panel(Lectura());
        panel.Find("[data-accion=crear-ajuste]").Click();
        panel.FindAll("select").Last().Change("no");
        panel.Find("textarea").Input("Solo aviso");
        _mediador.Datos = Lectura() with { ContratoCerrado = true };
        _mediador.Alta = Task.FromException<Result<Guid>>(new ConfirmacionDeComandoInciertaException(new TimeoutException()));
        await GuardarAsync(panel);

        panel.Find("[role=alert]").TextContent.Should().Be(
            "No hemos podido confirmar si se ha guardado el ajuste. Revisa los ajustes del contrato antes de repetirlo.");
        panel.FindAll("textarea, [data-accion=crear-ajuste], [data-accion=incluir-requisito]").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_fin_sin_cambios_deja_el_dialogo_abierto_para_elegir_otro_dia()
    {
        var panel = Panel(Lectura(Ajuste(Hoy)));
        panel.Find("[data-accion=acabar-ajuste]").Click();
        _mediador.ErrorAlAcabar = AjusteRequisitoContratoErrores.SinCambios;
        await ConfirmarAsync(panel);
        panel.FindComponent<ModalFormulario>().Instance.MensajeError.Should().Be("Elige una fecha de fin distinta de la actual.");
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
            Hoy = inicio,
            FechaInicio = inicio,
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

    private static AtributosInclusionRequisito Atributos(int? dias) => new(
        ModoVigenciaRequisito.LaPoneElDocumento, null, dias, false, TiposContratacion.Todos, false, null,
        AmbitoDocumentoRequisito.GeneralTec);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task La_inclusion_comprueba_la_tolerancia_del_tipo_antes_de_enviar(bool editar, bool admite)
    {
        var tipo = _mediador.Tipos.Single() with { AdmiteTolerancia = admite };
        _mediador.Tipos = [tipo];
        var ajuste = new AjusteContratoDto(Guid.NewGuid(), Guid.NewGuid(), Hoy, null, "Exigencia local", null, Atributos(null));
        var inclusion = new InclusionContratoDto(tipo.Id, tipo.Nombre, EntidadRequisito.Empresa, ajuste) { AdmiteTolerancia = admite };
        var panel = Panel(Lectura() with { Requisitos = [], Inclusiones = editar ? [inclusion] : [] });
        panel.Find(editar ? "[data-accion=cambiar-ajuste]" : "[data-accion=incluir-requisito]").Click();
        if (!editar) panel.FindAll("select").First().Change(tipo.Id.ToString());
        panel.FindAll("textarea").Last().Input("Control adicional");
        await panel.FindComponent<CampoTexto>().Find("input").InputAsync(new ChangeEventArgs { Value = "3" });
        await GuardarAsync(panel);

        if (!admite)
        {
            _mediador.Enviados.Should().NotContain(c => c is CrearAjusteRequisitoContratoCommand || c is CambiarAjusteRequisitoContratoCommand);
            panel.FindComponent<DrawerFormulario>().Instance.MotivoGuardarDeshabilitado.Should().Contain("no admite tolerancia");
            await panel.FindComponent<CampoTexto>().Find("input").InputAsync(new ChangeEventArgs { Value = "0" });
            await GuardarAsync(panel);
        }
        var atributos = editar
            ? _mediador.Enviados.OfType<CambiarAjusteRequisitoContratoCommand>().Single().Atributos
            : _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Single().Atributos;
        atributos!.ToleranciaDias.Should().Be(admite ? 3 : 0);
    }

    [Fact]
    public async Task Se_puede_incluir_un_tipo_sin_plantilla_y_su_nivel_no_ofrece_No_aplica()
    {
        var tipo = _mediador.Tipos.Single();
        var otro = new TipoDocumentoParaIncluirDto(Guid.NewGuid(), "Acreditación", AmbitoAplicacion.Trabajador, true);
        _mediador.Tipos = [tipo, otro];
        var panel = Panel(Lectura() with { Requisitos = [] });
        panel.Find("[data-accion=incluir-requisito]").Click();
        _mediador.Enviados.OfType<ObtenerTiposDocumentoParaIncluirQuery>().Single().ContratoAccesoId.Should().Be(_contrato);
        var selector = panel.FindAll("select").First();
        selector.QuerySelectorAll("option").Skip(1).Select(o => o.TextContent).Should().Equal(tipo.Nombre, otro.Nombre);
        selector.Change(tipo.Id.ToString());
        panel.FindAll("textarea").Last().Input("Exigencia local");
        var atributos = Atributos(null);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Si_se_archivo_el_tipo_se_puede_acabar_la_inclusion_y_anularla_solo_si_es_futura(bool futura)
    {
        var inicio = futura ? Hoy.AddDays(1) : Hoy;
        var ajuste = new AjusteContratoDto(Guid.NewGuid(), Guid.NewGuid(), inicio, null, "Exigencia local", null, Atributos(null));
        var tipo = _mediador.Tipos.Single();
        var inclusion = new InclusionContratoDto(tipo.Id, tipo.Nombre, EntidadRequisito.Empresa, ajuste)
        {
            TipoArchivado = true,
        };
        var panel = Panel(Lectura() with { Requisitos = [], Inclusiones = [inclusion] });

        var fila = panel.Find("[data-ajuste]");
        fila.QuerySelector("[data-accion=cambiar-ajuste]").Should().BeNull();
        fila.QuerySelector("[data-accion=acabar-ajuste]").Should().NotBeNull();
        (fila.QuerySelector("[data-accion=anular-ajuste]") is not null).Should().Be(futura);
    }

    [Theory]
    [InlineData("es-ES", "No tienes permiso para cambiar los requisitos de este contrato de acceso.")]
    [InlineData("ca-ES", "No tens permís per canviar els requisits d'aquest contracte d'accés.")]
    public async Task Al_retirar_el_permiso_con_el_dialogo_abierto_se_explica_y_se_releen_las_acciones(string idioma, string aviso)
    {
        var anterior = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(idioma);
            var panel = Panel(Lectura());
            panel.Find("[data-accion=crear-ajuste]").Click();
            panel.FindAll("select").Last().Change("no");
            panel.Find("textarea").Input("Solo aviso");
            _mediador.Gestionable = false;
            _mediador.Alta = Task.FromResult(Result.Fallo<Guid>(AutorizacionInboundErrores.SinCapacidad));
            await GuardarAsync(panel);

            panel.Find("[role=alert]").TextContent.Should().Be(aviso);
            panel.FindAll("textarea, [data-accion=crear-ajuste], [data-accion=incluir-requisito]").Should().BeEmpty();
        }
        finally { CultureInfo.CurrentUICulture = anterior; }
    }

    [Fact]
    public async Task El_selector_comparte_turno_con_el_panel_y_descarta_la_denegacion_anterior_al_cambio_de_fin()
    {
        var pendiente = new TaskCompletionSource<IReadOnlyList<TipoDocumentoParaIncluirDto>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mediador.TiposPendientes = pendiente.Task;
        var panel = Panel(Lectura());
        panel.Find("[data-accion=incluir-requisito]").Click();
        _mediador.Enviados.OfType<ObtenerTiposDocumentoParaIncluirQuery>().Should().ContainSingle();

        var fin = Hoy.AddDays(10);
        _mediador.Datos = Lectura() with { FechaFin = fin };
        panel.Render(p => p.Add(c => c.FechaFin, fin));
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().ContainSingle();
        pendiente.SetResult(null);

        await panel.WaitForAssertionAsync(() =>
        {
            panel.Find("select").TextContent.Should().Contain(_mediador.Tipos.Single().Nombre);
            panel.FindAll("[role=alert]").Should().BeEmpty();
            _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(2);
            _mediador.Enviados.OfType<ObtenerTiposDocumentoParaIncluirQuery>().Should().HaveCount(2);
        });
    }

    [Fact]
    public async Task Cambiar_el_fin_actualiza_el_limite_del_dialogo_sin_perder_la_inclusion_en_curso()
    {
        var tipo = _mediador.Tipos.Single();
        var panel = Panel(Lectura());
        panel.Find("[data-accion=incluir-requisito]").Click();
        panel.Find("select").Change(tipo.Id.ToString());
        panel.FindAll("textarea").Last().Input("Exigencia local");

        var fin = Hoy.AddDays(10);
        _mediador.Datos = Lectura() with { FechaFin = fin };
        panel.Render(p => p.Add(c => c.FechaFin, fin));
        panel.FindComponents<CampoFecha>().First().Instance.Maximo.Should().Be(fin);
        await GuardarAsync(panel);

        var alta = _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Single();
        alta.TipoDocumentoId.Should().Be(tipo.Id);
        alta.Motivo.Should().Be("Exigencia local");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Volver_al_mismo_contrato_durante_el_alta_o_su_relectura_no_recarga_ni_anuncia_la_visita_anterior(bool duranteElAlta)
    {
        var panel = Panel(Lectura());
        panel.Find("[data-accion=crear-ajuste]").Click();
        panel.FindAll("select").Last().Change("no");
        panel.Find("textarea").Input("Solo aviso");
        var alta = new TaskCompletionSource<Result<Guid>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var relectura = new TaskCompletionSource<RequisitosNoAplicaContratoDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (duranteElAlta) _mediador.Alta = alta.Task;
        else _mediador.LecturaPendiente = relectura.Task;
        var guardado = GuardarAsync(panel);
        await panel.WaitForAssertionAsync(() =>
        {
            _mediador.Enviados.OfType<CrearAjusteRequisitoContratoCommand>().Should().ContainSingle();
            _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>().Should().HaveCount(duranteElAlta ? 1 : 2);
        });

        var otro = Guid.NewGuid();
        _mediador.Datos = new(otro, false, Hoy, []);
        panel.Render(p => p.Add(c => c.ContratoId, otro));
        _mediador.Datos = Lectura();
        panel.Render(p => p.Add(c => c.ContratoId, _contrato));
        if (duranteElAlta) alta.SetResult(Result.Exito(Guid.NewGuid()));
        else relectura.SetResult(null);
        await guardado;

        await panel.WaitForAssertionAsync(() => panel.FindAll("[data-accion=crear-ajuste]").Should().ContainSingle());
        _mediador.Enviados.OfType<ObtenerRequisitosNoAplicaContratoQuery>()
            .Count(q => q.ContratoAccesoId == _contrato).Should().Be(duranteElAlta ? 2 : 3);
        Services.GetRequiredService<ToastService>().Mensajes.Should().BeEmpty();
    }

    [Fact]
    public void Si_se_pierde_la_gestion_antes_de_abrir_el_selector_se_avisa_y_se_releen_las_acciones()
    {
        var panel = Panel(Lectura());
        _mediador.Gestionable = false;
        panel.Find("[data-accion=incluir-requisito]").Click();

        panel.Find("[role=alert]").TextContent.Should().Be("No tienes permiso para cambiar los requisitos de este contrato de acceso.");
        panel.FindAll("textarea, [data-accion=crear-ajuste], [data-accion=incluir-requisito]").Should().BeEmpty();
    }

    [Fact]
    public void Si_el_contrato_se_cierra_antes_de_abrir_el_selector_se_avisa_del_cierre_y_no_de_un_permiso()
    {
        var panel = Panel(Lectura());
        _mediador.Gestionable = false;
        _mediador.Datos = Lectura() with { ContratoCerrado = true };
        panel.Find("[data-accion=incluir-requisito]").Click();

        panel.Find("[role=alert]").TextContent.Should().Be("El contrato se ha cerrado y ya no admite este cambio.");
        panel.FindAll("textarea, [data-accion=crear-ajuste], [data-accion=incluir-requisito]").Should().BeEmpty();
    }

    [Fact]
    public void Sin_gestion_se_lee_el_ajuste_pero_no_se_ofrecen_acciones()
    {
        _mediador.Gestionable = false;
        var panel = Panel(Lectura(Ajuste(Hoy.AddDays(1))));
        panel.Find("[data-ajuste]").TextContent.Should().Contain("Revisión semestral");
        panel.FindAll("button[data-accion]").Should().BeEmpty();
    }

    private sealed class RelojDeAjustes : TimeProvider
    {
        public DateOnly Dia { get; set; } = Hoy;
        public override DateTimeOffset GetUtcNow() => new(Dia.ToDateTime(new TimeOnly(10, 0), DateTimeKind.Utc));
    }

    private sealed class MediadorFalso : IMediator
    {
        public RequisitosNoAplicaContratoDto Datos { get; set; } = default!;
        public bool Gestionable { get; set; } = true;
        public Task<Result<Guid>>? Alta { get; set; }
        public Task<RequisitosNoAplicaContratoDto?>? LecturaPendiente { get; set; }
        public Task<IReadOnlyList<TipoDocumentoParaIncluirDto>?>? TiposPendientes { get; set; }
        public Error? ErrorAlCambiar { get; set; }
        public Error? ErrorAlAcabar { get; set; }
        public List<object> Enviados { get; } = [];
        public IReadOnlyList<TipoDocumentoParaIncluirDto> Tipos { get; set; } =
            [new(Guid.NewGuid(), "Seguro de responsabilidad civil", AmbitoAplicacion.Empresa, false)];

        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            Enviados.Add(request);
            if (request is ObtenerRequisitosNoAplicaContratoQuery && LecturaPendiente is { } lectura)
            {
                LecturaPendiente = null;
                return (Task<TResponse>)(object)lectura;
            }
            if (request is ObtenerTiposDocumentoParaIncluirQuery && TiposPendientes is { } tipos)
            {
                TiposPendientes = null;
                return (Task<TResponse>)(object)tipos;
            }
            if (request is CrearAjusteRequisitoContratoCommand && Alta is { } alta)
                return (Task<TResponse>)(object)alta;
            object? respuesta = request switch
            {
                ObtenerRequisitosNoAplicaContratoQuery => Datos,
                ObtenerRespaldosNoAplicaContratoQuery => Gestionable ? Array.Empty<RespaldoNoAplicaDto>() : null,
                ObtenerTiposDocumentoParaIncluirQuery => Gestionable ? Tipos : null,
                CambiarAjusteRequisitoContratoCommand when ErrorAlCambiar is { } fallo => Result.Fallo<Guid>(fallo),
                CambiarAjusteRequisitoContratoCommand c when c.Version != Datos.Requisitos.SelectMany(r => r.Ajustes)
                    .Concat(Datos.Inclusiones.Select(i => i.Ajuste)).Single(a => a.AjusteId == c.AjusteId).Version =>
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
