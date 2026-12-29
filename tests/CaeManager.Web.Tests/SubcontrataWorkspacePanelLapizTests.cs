using Bunit;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Subcontratas.Queries.ObtenerCentrosConActividadDeSubcontrata;
using CaeManager.Application.Subcontratas.Queries.ObtenerCredencialAccesoSubcontrataSinContrasena;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontratas;
using CaeManager.Application.Subcontratas.Queries.ObtenerSupervisionSubcontrata;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Domain.Subcontratas;
using CaeManager.Infrastructure.Identity;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Subcontratas.Components;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CaeManager.Web.Tests;

/// <summary>
/// Patrón de listados sin menú «⋯» (decisión 2026-10-08) en Subcontratas: editar se hace desde
/// la vista rápida, con el lápiz de su cabecera —que está en todas las pestañas— o con la tecla
/// «e» del listado, que llega al panel como una petición de edición de un solo uso. Editar
/// carga las credenciales del portal de la Subcontrata, así que un rol de Consulta no entra por
/// ninguno de los dos caminos. Mismo contrato que <see cref="EmpresaWorkspacePanelLapizTests"/>.
/// </summary>
public class SubcontrataWorkspacePanelLapizTests : BunitContext
{
    private const string Lapiz = "button[aria-label='Editar la información de la subcontrata']";
    private static readonly Guid Id = Guid.NewGuid();

    private MediadorPorFuncion _mediador = null!;
    private readonly TaskCompletionSource<CaeManager.Domain.Common.Result> _registro = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _cargasQueFallan;
    private int _cargasSinFicha;

    private readonly List<string> _pestanasPedidas = [];
    private SupervisionSubcontrataDto _supervision = new([], []);

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void La_supervision_del_panel_explica_el_vinculo_que_falta_con_el_Cliente(bool falta, int avisos)
    {
        _supervision = new SupervisionSubcontrataDto(
            [new SupervisionCentroDto(Guid.NewGuid(), "Almacén Vigo", "Cyberdyne Ibérica S.A.", [], falta)], []);

        var cut = Renderizar("supervision");

        cut.FindAll(".centro-supervision-subcontrata-360 p.fila-supervision-detalle")
            .Where(p => p.TextContent.Contains("Falta vincular la Subcontrata con el Cliente Cyberdyne Ibérica S.A."))
            .Should().HaveCount(avisos);
    }

    private IRenderedComponent<SubcontrataWorkspacePanel> Renderizar(string pestana, string rol = Roles.GestorCae)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.ConRolDeEscritura(rol);
        Services.AddLocalization();
        _mediador = new MediadorPorFuncion(p => p switch
        {
            CaeManager.Application.Subcontratas.Commands.RegistrarVerificacionExterna.RegistrarVerificacionExternaSubcontrataCommand => _registro.Task,
            ObtenerSubcontrataPorIdQuery when _cargasQueFallan-- > 0 => throw new InvalidOperationException("Fallo simulado de la carga."),
            ObtenerSubcontrataPorIdQuery when _cargasSinFicha-- > 0 => null,
            ObtenerSubcontrataPorIdQuery => new SubcontrataDetalleDto(
                Id, "Pinturas Lauburu S.A.", "A-48.007.615", DateTime.UtcNow, [], [], Guid.NewGuid(), NivelServicioSubcontrata.Gestionada,
                Notas: null, NotaInternaVisible: true),
            ObtenerSubcontratasQuery q => new ResultadoPaginado<SubcontrataListaDto>([], 0, q.Pagina, q.TamanoPagina),
            ObtenerTrabajadoresQuery q => new ResultadoPaginado<TrabajadorListaDto>([], 0, q.Pagina, q.TamanoPagina),
            ObtenerCentrosConActividadDeSubcontrataQuery => (IReadOnlyList<CentroConActividadDto>)[],
            ObtenerSupervisionSubcontrataQuery => _supervision,
            ObtenerClientesParaSelectorQuery => (IReadOnlyList<ClienteSelectorDto>)[],
            ObtenerEmpresasParaSelectorQuery => (IReadOnlyList<EmpresaSelectorDto>)[],
            ObtenerCredencialAccesoSubcontrataSinContrasenaQuery => null,
            _ => throw new NotSupportedException($"Consulta no prevista en este test: {p.GetType().Name}.")
        });
        Services.AddScoped<IMediator>(_ => _mediador);
        Services.AddScoped<ToastService>();
        Services.TryAddScoped<ContextWorkspaceService>();

        return Render<SubcontrataWorkspacePanel>(p => p
            .Add(x => x.EntidadId, Id)
            .Add(x => x.PestanaActiva, pestana)
            .Add(x => x.PestanaActivaChanged, EventCallback.Factory.Create<string>(this, _pestanasPedidas.Add)));
    }

    private bool EntroEnEdicion => _mediador.Enviadas.OfType<ObtenerCredencialAccesoSubcontrataSinContrasenaQuery>().Any();

    [Fact]
    public void La_cabecera_lleva_el_lapiz_y_el_icono_360_a_la_pagina_completa()
    {
        var cut = Renderizar("informacion");

        cut.Find(Lapiz).GetAttribute("title").Should().Be("Editar (e)");
        cut.Find("a.boton-360-pagina").GetAttribute("href").Should().Be($"/subcontratas/{Id}");
    }

    [Fact]
    public async Task El_lapiz_entra_en_edicion_y_desaparece_mientras_se_edita()
    {
        var cut = Renderizar("informacion");
        EntroEnEdicion.Should().BeFalse("punto de partida: en lectura");

        await cut.Find(Lapiz).ClickAsync(new MouseEventArgs());

        EntroEnEdicion.Should().BeTrue();
        cut.FindAll(Lapiz).Should().BeEmpty("ya se está editando");
        _pestanasPedidas.Should().BeEmpty("ya estaba en «Información»");
    }

    /// <summary>El formulario vive en «Información»: desde otra pestaña, el lápiz lleva primero allí.</summary>
    [Fact]
    public async Task Desde_otra_pestana_el_lapiz_lleva_a_Informacion_y_entra_en_edicion()
    {
        var cut = Renderizar("supervision");

        await cut.Find(Lapiz).ClickAsync(new MouseEventArgs());

        _pestanasPedidas.Should().Equal(["informacion"]);
        EntroEnEdicion.Should().BeTrue();
    }

    [Fact]
    public async Task La_peticion_de_edicion_de_la_tecla_e_equivale_a_pulsar_el_lapiz()
    {
        var cut = Renderizar("informacion");
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();

        await cut.InvokeAsync(() => workspace.AbrirEnEdicionAsync(EntidadWorkspace.Subcontrata, Id, "Pinturas Lauburu S.A."));

        cut.WaitForAssertion(() => cut.FindAll(Lapiz).Should().BeEmpty("entró en edición"));
        EntroEnEdicion.Should().BeTrue();
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Subcontrata, Id).Should().BeFalse("el panel la consumió");
    }

    /// <summary>La petición puede llegar antes que el panel: la atiende el final de su cadena de cargas.</summary>
    [Fact]
    public async Task Una_peticion_que_llego_antes_de_montar_el_panel_se_atiende_al_cargar()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var workspace = new ContextWorkspaceService();
        Services.AddScoped(_ => workspace);
        await workspace.AbrirEnEdicionAsync(EntidadWorkspace.Subcontrata, Id, "Pinturas Lauburu S.A.");

        var cut = Renderizar("informacion");

        cut.WaitForAssertion(() => cut.FindAll(Lapiz).Should().BeEmpty("entró en edición al terminar de cargar"));
        EntroEnEdicion.Should().BeTrue();
    }

    /// <summary>
    /// Una petición de edición no sobrevive a la carga fallida de su ficha: si se quedara
    /// pendiente, un reintento con éxito entraría en edición sin que nadie lo pidiera.
    /// </summary>
    [Fact]
    public async Task Si_la_ficha_no_carga_la_peticion_de_edicion_se_descarta()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var workspace = new ContextWorkspaceService();
        Services.AddScoped(_ => workspace);
        await workspace.AbrirEnEdicionAsync(EntidadWorkspace.Subcontrata, Id, "Pinturas Lauburu S.A.");
        _cargasQueFallan = 1;

        var cut = Renderizar("informacion");

        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerSubcontrataPorIdQuery>().Should().ContainSingle(
            "control positivo: la carga se intentó y falló"));
        cut.FindAll(Lapiz).Should().BeEmpty("control positivo: sin detalle no hay cabecera");
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Subcontrata, Id).Should().BeFalse("la carga fallida la descartó");
        EntroEnEdicion.Should().BeFalse();
    }

    /// <summary>Lo mismo si la ficha no existe (o ya no se ve): la consulta no falla, devuelve vacío.</summary>
    [Fact]
    public async Task Si_la_ficha_no_existe_la_peticion_de_edicion_se_descarta()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var workspace = new ContextWorkspaceService();
        Services.AddScoped(_ => workspace);
        await workspace.AbrirEnEdicionAsync(EntidadWorkspace.Subcontrata, Id, "Pinturas Lauburu S.A.");
        _cargasSinFicha = 1;
        ComponentFactories.AddStub<PanelNoEncontrado>();

        var cut = Renderizar("informacion");

        cut.WaitForAssertion(() => _mediador.Enviadas.OfType<ObtenerSubcontrataPorIdQuery>().Should().ContainSingle(
            "control positivo: la carga se intentó"));
        cut.FindAll(Lapiz).Should().BeEmpty("control positivo: sin detalle no hay cabecera");
        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Subcontrata, Id).Should().BeFalse("la ficha inexistente la descartó");
        EntroEnEdicion.Should().BeFalse();
    }

    [Fact]
    public async Task Una_peticion_para_otra_ficha_no_pone_esta_en_edicion()
    {
        var cut = Renderizar("informacion");
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();

        await cut.InvokeAsync(() => workspace.AbrirEnEdicionAsync(EntidadWorkspace.Subcontrata, Guid.NewGuid(), "Andamios Bidasoa S.L."));

        EntroEnEdicion.Should().BeFalse();
        cut.FindAll(Lapiz).Should().ContainSingle();
    }

    [Fact]
    public async Task Un_rol_de_Consulta_no_tiene_lapiz_ni_entra_en_edicion_con_la_tecla_e()
    {
        var cut = Renderizar("informacion", Roles.Consulta);
        var workspace = Services.GetRequiredService<ContextWorkspaceService>();

        cut.Find("a.boton-360-pagina").Should().NotBeNull("control positivo: la cabecera está pintada");
        cut.FindAll(Lapiz).Should().BeEmpty();

        await cut.InvokeAsync(() => workspace.AbrirEnEdicionAsync(EntidadWorkspace.Subcontrata, Id, "Pinturas Lauburu S.A."));

        workspace.ConsumirEdicionSolicitada(EntidadWorkspace.Subcontrata, Id).Should().BeFalse(
            "control positivo: la petición llegó al panel, que la consumió sin atenderla");
        EntroEnEdicion.Should().BeFalse("editar es la puerta a las credenciales del portal de la Subcontrata");
    }

    [Fact]
    public async Task La_evidencia_de_una_verificacion_no_pasa_a_la_que_se_abre_despues()
    {
        var cut = Renderizar("supervision");
        object? Llamar(string metodo, params object?[] args) => typeof(SubcontrataWorkspacePanel)
            .GetMethod(metodo, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(cut.Instance, args);
        typeof(SubcontrataWorkspacePanel).GetField("_tiposVerificables", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(cut.Instance, new List<CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento.TipoDocumentoListaDto> { null! });
        await cut.InvokeAsync(() => (Task)Llamar("AbrirRegistrarVerificacionAsync")!);
        var retener = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var archivo = new ArchivoNavegadorFalso("primera.pdf", [1, 2, 3]) { Retener = retener };
        var lectura = cut.InvokeAsync(() => (Task)typeof(SubcontrataWorkspacePanel).GetMethod("ManejarEvidenciaSeleccionadaAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(cut.Instance, [new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([archivo])])!);

        await cut.InvokeAsync(() => { Llamar("CerrarDrawerVerificacion", false); return (Task)Llamar("AbrirRegistrarVerificacionAsync")!; });
        retener.SetResult();
        await lectura;

        typeof(SubcontrataWorkspacePanel).GetField("_evidenciaNombre", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(cut.Instance).Should().BeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task El_registro_que_termina_tarde_no_cierra_ni_ensucia_el_formulario_siguiente(bool falla, bool otraApertura)
    {
        const System.Reflection.BindingFlags privados = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var cut = Renderizar("supervision");
        object? Llamar(string metodo, params object?[] args) => typeof(SubcontrataWorkspacePanel).GetMethod(metodo, privados)!.Invoke(cut.Instance, args);
        void Poner(string campo, object valor) => typeof(SubcontrataWorkspacePanel).GetField(campo, privados)!.SetValue(cut.Instance, valor);
        object? Leer(string campo) => typeof(SubcontrataWorkspacePanel).GetField(campo, privados)!.GetValue(cut.Instance);
        Poner("_tiposVerificables", new List<CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento.TipoDocumentoListaDto> { null! });
        await cut.InvokeAsync(() => (Task)Llamar("AbrirRegistrarVerificacionAsync")!);
        await cut.InvokeAsync(() => (Task)Llamar("ManejarEvidenciaSeleccionadaAsync",
            new Microsoft.AspNetCore.Components.Forms.InputFileChangeEventArgs([new ArchivoNavegadorFalso("primera.pdf", new byte[500])]))!);
        var presupuesto = (CaeManager.Application.Common.PresupuestoMemoriaDocumentos)Services.GetRequiredService<CaeManager.Application.Common.IPresupuestoMemoriaDocumentos>();
        presupuesto.Reservado.Should().Be(500);
        Poner("_verificacionCentroId", Guid.NewGuid().ToString());
        Poner("_verificacionTipoId", Guid.NewGuid().ToString());
        var registro = cut.InvokeAsync(() => (Task)Llamar("GuardarVerificacionAsync")!);
        presupuesto.Reservado.Should().Be(0, "el almacén reserva por su cuenta y no debe esperar a esta reserva");

        if (!otraApertura)
        {
            _registro.SetException(new IOException());
            await registro;
            Leer("_drawerVerificacionVisible").Should().Be(true);
            Leer("_evidenciaNombre").Should().Be("primera.pdf");
            presupuesto.Reservado.Should().Be(500, "el formulario conserva la evidencia para reintentar");
            await cut.InvokeAsync(() => (Task)Llamar("CerrarDrawerVerificacion", false)!);
            presupuesto.Reservado.Should().Be(0);
            return;
        }

        await cut.InvokeAsync(() => { Llamar("CerrarDrawerVerificacion", false); return (Task)Llamar("AbrirRegistrarVerificacionAsync")!; });
        Leer("_guardandoVerificacion").Should().Be(false);
        if (falla) _registro.SetException(new IOException());
        else _registro.SetResult(CaeManager.Domain.Common.Result.Exito());
        await registro;

        Leer("_drawerVerificacionVisible").Should().Be(true);
        Leer("_mensajeErrorVerificacion").Should().BeNull();
        Services.GetRequiredService<ToastService>().Mensajes.Should().ContainSingle()
            .Which.Tono.Should().Be(falla ? TonoToast.Error : TonoToast.Exito);
    }
}
