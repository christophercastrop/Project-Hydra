using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.CrearContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerTiposDocumentoParaIncluir;
using CaeManager.Application.Inbound.ContratosAcceso.QueSeLePedira;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Components.Workspace;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Components;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Pages;
using CaeManager.Infrastructure.Identity;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.Web.Tests;

/// <summary>Alta en tres pasos (Chris, 2026-12-24): contrato general o propio, nombre y requisitos por Centro.</summary>
public partial class ContratosAccesoPantallasTests
{
    private static readonly Guid GeneralId = Guid.Parse("99999999-0000-0000-0000-000000000001");
    private static readonly Guid TipoLey = Guid.Parse("88888888-0000-0000-0000-000000000001");
    private static readonly Guid TipoPropio = Guid.Parse("88888888-0000-0000-0000-000000000002");
    private static readonly Guid TipoNuevo = Guid.Parse("88888888-0000-0000-0000-000000000003");
    private const string Dejar = "[data-pieza=dejar-de-exigir]";

    // Un contrato general del Centro que ya tiene otra Empresa contratista.
    private static MediadorDePrueba ConGeneral(bool dosCentros = false) => new()
    {
        Contratos = [Contrato(fin: new DateOnly(2099, 12, 31), id: GeneralId) with { ContratoGeneralId = GeneralId, EmpresaContratistaId = EmpresaNuevaId }],
        CentrosAlta = dosCentros ? DosCentros() : [DosCentros()[0]],
    };

    private static RequisitoQueSePideDto Pedido(Guid tipo, string nombre, NivelExigencia nivel, EfectoRequisito efecto = EfectoRequisito.BloqueaAcceso) =>
        new(tipo, nombre, nivel, efecto, null, [new NivelQueSePideDto(nivel, TipoPlantillaRequisitos.DeCentro, efecto, null, null, [], 0)]);

    private static MediadorDePrueba ConRequisitos(bool dosCentros = false) => new()
    {
        CentrosAlta = dosCentros ? DosCentros() : [DosCentros()[0]],
        TiposParaIncluir = [new(TipoNuevo, "Plan de emergencia", AmbitoAplicacion.Empresa, false)],
        RespuestaRequisitos = q => Result.Exito(new QueSeLePediraInboundDto(q.CentroId!.Value, ClienteId, null, null,
            [Pedido(TipoLey, "Evaluación de riesgos", NivelExigencia.N1), Pedido(TipoPropio, "Seguro de responsabilidad", NivelExigencia.N3)], [])),
    };

    private static async Task ElegirEmpresaYContactoAsync(IRenderedComponent<ContratosAccesoLista> cut)
    {
        await ElegirEmpresaDelAltaAsync(cut, EmpresaId);
        await EscribirContactoAsync(cut, 0, "Ana Pérez");
        await EscribirContactoAsync(cut, 1, "ana@example.com");
        await BotonPie(cut, "Continuar al contrato").ClickAsync(new MouseEventArgs());
        cut.WaitForElement("[data-pieza=centros]");
    }

    private async Task<IRenderedComponent<ContratosAccesoLista>> EnRequisitosAsync(MediadorDePrueba mediador)
    {
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        if (mediador.CentrosAlta.Count > 1)
            await MarcarSurAsync(cut);
        await IrARequisitosAsync(cut);
        return cut;
    }

    private static Task AbrirGrupoAsync(IRenderedComponent<ContratosAccesoLista> cut, string grupo) =>
        cut.Find($"[data-grupo={grupo}] .rda-abre").ClickAsync(new MouseEventArgs());

    private static Task PulsarAsync(IRenderedComponent<ContratosAccesoLista> cut, string dentroDe, string texto) =>
        cut.FindAll($"{dentroDe} button").Single(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    private static async Task EscribirAsync(IRenderedComponent<ContratosAccesoLista> cut, string dentroDe, int indice, string valor)
    {
        await cut.FindAll($"{dentroDe} input")[indice].InputAsync(new ChangeEventArgs { Value = valor });
        await cut.FindAll($"{dentroDe} input")[indice].BlurAsync(new FocusEventArgs());
    }

    private static CrearContratoAccesoCommand AltaEnviada(IRenderedComponent<ContratosAccesoLista> cut, MediadorDePrueba mediador)
    {
        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().ContainSingle(), TimeSpan.FromSeconds(5));
        return mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Single();
    }

    [Theory]
    [InlineData(Roles.Administrador, "?alta=true", true)]
    [InlineData(Roles.Consulta, "?alta=true", false)]
    [InlineData(Roles.Administrador, "", false)]
    public void El_boton_de_otra_pantalla_abre_el_alta_solo_a_quien_puede_escribir(string rol, string consulta, bool abre)
    {
        this.ConRolDeEscritura(rol);
        Preparar(new MediadorDePrueba());
        Services.GetRequiredService<NavigationManager>().NavigateTo("/inbound/contratos" + consulta);

        var cut = Cargada(Render<ContratosAccesoLista>());

        cut.FindComponent<AltaContratoAccesoDrawer>().Instance.Visible.Should().Be(abre);
    }

    [Theory]
    [InlineData(EntidadWorkspace.ContratoAcceso, true)]
    [InlineData(EntidadWorkspace.Trabajador, false)]
    public async Task Al_guardar_un_contrato_en_la_Vista_rapida_el_listado_se_relee(EntidadWorkspace guardada, bool relee)
    {
        var mediador = new MediadorDePrueba { Contratos = [Contrato(fin: new DateOnly(2099, 12, 31))] };
        Preparar(mediador);
        var cut = Cargada(Render<ContratosAccesoLista>());
        int Indices() => mediador.Enviadas.OfType<ObtenerContratosAccesoQuery>().Count(q => q.IdsPagina is null);
        var antes = Indices();

        // La petición del índice sale dentro del propio aviso, así que no hace falta esperar a un repintado.
        await cut.InvokeAsync(() => Workspace.NotificarEntidadGuardada(guardada, Guid.NewGuid()));
        Indices().Should().Be(relee ? antes + 1 : antes);

        cut.Instance.Dispose();
        await cut.InvokeAsync(() => Workspace.NotificarEntidadGuardada(EntidadWorkspace.ContratoAcceso, Guid.NewGuid()));
        Indices().Should().Be(relee ? antes + 1 : antes, "una pantalla cerrada no vuelve a leer");
    }

    [Fact]
    public async Task Con_contrato_general_en_el_Centro_se_asigna_a_el_sin_pedir_fechas_ni_condiciones()
    {
        var mediador = ConGeneral();
        var cut = await AbrirAltaAsync(mediador);
        await ElegirEmpresaYContactoAsync(cut);
        await MarcarCentroAsync(cut, CentroId);

        cut.Find("[data-general=asignar]").HasAttribute("checked").Should().BeTrue("es lo habitual en ese Centro");
        cut.FindAll("[data-pieza=terminos-del-general]").Should().ContainSingle();
        cut.FindAll("input[data-campo-fecha]").Should().BeEmpty();
        await DarDeAltaAsync(cut, "Asignar Empresa contratista");

        var alta = AltaEnviada(cut, mediador);
        alta.AsignarAContratoGeneralId.Should().Be(GeneralId);
        alta.FechaInicio.Should().Be(new DateOnly(2020, 1, 1));
        alta.Condiciones.Should().BeNull();
        alta.ComoContratoGeneral.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Con_dos_contratos_generales_se_asigna_al_que_ya_ha_empezado(bool futuroPrimero)
    {
        var hoy = CaeManager.Domain.Common.DiaDeNegocio.Hoy();
        var futuroId = Guid.Parse("99999999-0000-0000-0000-000000000002");
        // El que está en curso solo aparece por otra de sus Empresas contratistas, no por su primera fila.
        var enCurso = Contrato(fin: hoy.AddDays(30), id: Guid.Parse("99999999-0000-0000-0000-000000000003"))
            with
        { ContratoGeneralId = GeneralId, EmpresaContratistaId = EmpresaNuevaId };
        var futuro = Contrato(inicio: hoy.AddDays(31), id: futuroId)
            with
        { ContratoGeneralId = futuroId, EmpresaContratistaId = EmpresaNuevaId };
        var mediador = ConGeneral();
        mediador.Contratos = futuroPrimero ? [futuro, enCurso] : [enCurso, futuro];
        var cut = await AbrirAltaAsync(mediador);
        await ElegirEmpresaYContactoAsync(cut);
        await MarcarCentroAsync(cut, CentroId);
        await DarDeAltaAsync(cut, "Asignar Empresa contratista");

        AltaEnviada(cut, mediador).AsignarAContratoGeneralId.Should().Be(GeneralId);
    }

    [Fact]
    public async Task En_un_Centro_con_contrato_general_se_puede_crear_uno_propio_que_no_es_general()
    {
        var mediador = ConGeneral();
        var cut = await AbrirAltaAsync(mediador);
        await ElegirEmpresaYContactoAsync(cut);
        await MarcarCentroAsync(cut, CentroId);
        await cut.Find("[data-general=propio]").ChangeAsync(new ChangeEventArgs { Value = "on" });
        await cut.FindAll("input[data-campo-fecha]")[0].InputAsync(new ChangeEventArgs { Value = "01/12/2026" });

        cut.FindAll("[data-pieza=como-contrato-general]").Should().BeEmpty("el Centro ya tiene uno");
        await DarDeAltaAsync(cut);

        var alta = AltaEnviada(cut, mediador);
        alta.AsignarAContratoGeneralId.Should().BeNull();
        alta.ComoContratoGeneral.Should().BeFalse();
        alta.FechaInicio.Should().Be(new DateOnly(2026, 12, 1));
    }

    [Fact]
    public async Task Un_alta_mixta_asigna_en_un_Centro_y_crea_el_contrato_en_el_otro()
    {
        var mediador = ConGeneral(dosCentros: true);
        var cut = await AbrirAltaAsync(mediador);
        await RellenarSoloPropioAsync(cut);

        cut.Find("[data-pieza=solo-contrato-propio]");
        await DarDeAltaAsync(cut, "Dar de alta contrato y asignar Empresa contratista");

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Should().ContainSingle(), TimeSpan.FromSeconds(5));
        var alta = mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Single();
        alta.PorCentro[CentroId].AsignarAContratoGeneralId.Should().Be(GeneralId);
        alta.PorCentro[CentroSurId].AsignarAContratoGeneralId.Should().BeNull();
        alta.PorCentro[CentroSurId].YaTieneContratoGeneral.Should().BeFalse();
    }

    private static async Task RellenarSoloPropioAsync(IRenderedComponent<ContratosAccesoLista> cut)
    {
        await ElegirEmpresaYContactoAsync(cut);
        await MarcarCentroAsync(cut, CentroId);
        await MarcarSurAsync(cut);
        await cut.FindAll("input[data-campo-fecha]")[0].InputAsync(new ChangeEventArgs { Value = "01/12/2026" });
    }

    [Fact]
    public async Task La_Empresa_contratista_que_ya_esta_en_el_general_solo_puede_tener_otro_propio()
    {
        var mediador = ConGeneral();
        mediador.Contratos = [mediador.Contratos[0] with { EmpresaContratistaId = EmpresaId }];
        var cut = await AbrirAltaAsync(mediador);
        await ElegirEmpresaYContactoAsync(cut);
        await MarcarCentroAsync(cut, CentroId);

        cut.Find("[data-pieza=contrato-general-del-centro]").TextContent.Should().Contain("ya está en el contrato general de Planta norte");
        await BotonPie(cut, "Revisar requisitos").ClickAsync(new MouseEventArgs());
        cut.FindAll("[data-pieza=requisitos-del-alta]").Should().BeEmpty();
    }

    [Fact]
    public async Task Un_segundo_contrato_en_el_mismo_Centro_pide_un_nombre_que_los_distinga()
    {
        var mediador = new MediadorDePrueba { Contratos = [Contrato(fin: new DateOnly(2099, 12, 31))], CentrosAlta = [DosCentros()[0]] };
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");

        await BotonPie(cut, "Revisar requisitos").ClickAsync(new MouseEventArgs());
        cut.Markup.Should().Contain("Escribe un nombre para distinguirlo.");
        cut.FindAll("[data-pieza=requisitos-del-alta]").Should().BeEmpty();

        var campo = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Nombre del contrato").Instance;
        await cut.InvokeAsync(() => campo.ValorChanged.InvokeAsync(" Obra de la nave B "));
        await DarDeAltaAsync(cut);

        AltaEnviada(cut, mediador).Nombre.Should().Be("Obra de la nave B");
    }

    [Fact]
    public async Task Marcado_como_contrato_general_se_crea_como_tal()
    {
        var mediador = new MediadorDePrueba();
        var cut = await AbrirAltaAsync(mediador);
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        await cut.Find("[data-pieza=como-contrato-general] input").ChangeAsync(new ChangeEventArgs { Value = true });
        await DarDeAltaAsync(cut);

        AltaEnviada(cut, mediador).ComoContratoGeneral.Should().BeTrue();
    }

    [Fact]
    public async Task El_paso_3_se_acepta_sin_tocar_nada_y_no_manda_cambios()
    {
        var mediador = ConRequisitos();
        var cut = await EnRequisitosAsync(mediador);

        cut.Find("[data-grupo=empresa]").TextContent.Should().Contain("2 documentos");
        cut.FindAll("[data-requisito]").Should().BeEmpty("los grupos llegan plegados");
        await BotonPie(cut, "Dar de alta contrato").ClickAsync(new MouseEventArgs());

        AltaEnviada(cut, mediador).Requisitos.Should().BeEquivalentTo(new RequisitosDelAlta());
    }

    [Fact]
    public async Task Lo_que_exige_la_ley_no_ofrece_ninguna_accion()
    {
        var cut = await EnRequisitosAsync(ConRequisitos());
        await AbrirGrupoAsync(cut, "empresa");

        var ley = cut.Find($"[data-requisito='{TipoLey}']");
        ley.TextContent.Should().Contain("Lo exige la ley");
        ley.QuerySelectorAll("button, input").Should().BeEmpty();
        cut.Find($"[data-requisito='{TipoPropio}']").QuerySelectorAll("button, input").Should().HaveCount(2);
    }

    [Fact]
    public async Task Dejar_de_exigir_no_admite_un_fin_anterior_al_inicio_del_contrato()
    {
        var cut = await AbrirAltaAsync(ConRequisitos());
        await RellenarAltaAsync(cut, "Ana Pérez", "ana@example.com");
        await cut.FindAll("input[data-campo-fecha]")[0].InputAsync(new ChangeEventArgs { Value = "01/03/2099" });
        await IrARequisitosAsync(cut);
        await AbrirGrupoAsync(cut, "empresa");
        var fila = $"[data-requisito='{TipoPropio}']";
        await PulsarAsync(cut, fila, "Dejar de exigir requisito");
        await EscribirAsync(cut, Dejar, 0, "Lo cubre la póliza del grupo");
        await EscribirAsync(cut, Dejar, 1, "Marta Gil");
        await EscribirAsync(cut, Dejar, 2, "01/02/2099");

        await PulsarAsync(cut, Dejar, "Dejar de exigir requisito");

        cut.Find(Dejar).TextContent.Should().Contain("La fecha no puede ser anterior al inicio del contrato.");
        cut.Find(fila).TextContent.Should().NotContain("No se exige en este contrato");
    }

    [Fact]
    public async Task Dejar_de_exigir_pide_motivo_y_quien_lo_autoriza_y_se_puede_deshacer()
    {
        var mediador = ConRequisitos();
        var cut = await EnRequisitosAsync(mediador);
        await AbrirGrupoAsync(cut, "empresa");
        var fila = $"[data-requisito='{TipoPropio}']";
        await PulsarAsync(cut, fila, "Dejar de exigir requisito");

        await PulsarAsync(cut, Dejar, "Dejar de exigir requisito");
        cut.Find(Dejar).TextContent.Should().Contain("Escribe el motivo.").And.Contain("Escribe quién lo autoriza.");

        await EscribirAsync(cut, Dejar, 0, "Lo cubre la póliza del grupo");
        await BotonPie(cut, "Dar de alta contrato").ClickAsync(new MouseEventArgs());
        cut.Find(Dejar).TextContent.Should().Contain("Termina de dejar de exigir este requisito o cancela para seguir.");
        mediador.Enviadas.OfType<CrearContratoAccesoCommand>().Should().BeEmpty("lo escrito a medias no se pierde en silencio");

        await EscribirAsync(cut, Dejar, 1, "Marta Gil");
        await PulsarAsync(cut, Dejar, "Dejar de exigir requisito");
        cut.Find(fila).TextContent.Should().Contain("No se exige en este contrato. Lo cubre la póliza del grupo. Autoriza: Marta Gil.");
        await PulsarAsync(cut, fila, "Volver a exigir requisito");
        cut.Find(fila).TextContent.Should().NotContain("No se exige");

        await PulsarAsync(cut, fila, "Dejar de exigir requisito");
        await EscribirAsync(cut, Dejar, 0, "Lo cubre la póliza del grupo");
        await EscribirAsync(cut, Dejar, 1, "Marta Gil");
        await PulsarAsync(cut, Dejar, "Dejar de exigir requisito");
        await BotonPie(cut, "Dar de alta contrato").ClickAsync(new MouseEventArgs());

        AltaEnviada(cut, mediador).Requisitos.NoExigidos.Should().Equal(
            new RequisitoNoExigidoEnElAlta(TipoPropio, "Lo cubre la póliza del grupo", "Marta Gil"));
    }

    [Fact]
    public async Task Un_requisito_deja_de_ser_obligatorio_solo_en_este_contrato()
    {
        var mediador = ConRequisitos();
        var cut = await EnRequisitosAsync(mediador);
        await AbrirGrupoAsync(cut, "empresa");
        await cut.Find($"[data-requisito='{TipoPropio}'] input").ChangeAsync(new ChangeEventArgs { Value = false });
        await BotonPie(cut, "Dar de alta contrato").ClickAsync(new MouseEventArgs());

        AltaEnviada(cut, mediador).Requisitos.Cambiados.Should().Equal(new ObligatoriedadEnElAlta(TipoPropio, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_requisito_anadido_va_a_todos_los_Centros_o_solo_al_que_se_mira(bool enTodos)
    {
        var mediador = ConRequisitos(dosCentros: true);
        var cut = await EnRequisitosAsync(mediador);
        if (!enTodos)
            await cut.Find("[data-pieza=anadir-requisito] label.campo-checkbox input").ChangeAsync(new ChangeEventArgs { Value = false });
        var selector = cut.FindComponents<CampoSelectAvanzado>().Single(c => c.Instance.Etiqueta == "Añadir requisito").Instance;
        await cut.InvokeAsync(() => selector.ValorChanged.InvokeAsync(TipoNuevo.ToString()));

        cut.Find("[data-grupo=anadidos]").TextContent.Should().Contain("Plan de emergencia");
        await BotonPie(cut, "Dar de alta 2 contratos").ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Should().ContainSingle(), TimeSpan.FromSeconds(5));
        var porCentro = mediador.Enviadas.OfType<CrearContratosAccesoCommand>().Single().PorCentro;
        porCentro[CentroId].Requisitos.Anadidos.Should().Equal(new RequisitoAnadidoEnElAlta(TipoNuevo, true));
        porCentro[CentroSurId].Requisitos.Anadidos.Should().HaveCount(enTodos ? 1 : 0);
    }

    [Fact]
    public async Task Si_no_se_leen_los_requisitos_se_dice_y_se_puede_reintentar()
    {
        var mediador = ConRequisitos();
        var leer = mediador.RespuestaRequisitos;
        mediador.RespuestaRequisitos = _ => throw new InvalidOperationException("detalle interno");
        var cut = await EnRequisitosAsync(mediador);

        cut.Find("[data-pieza=requisitos-del-alta]").TextContent.Should().Contain("No se pudieron cargar los requisitos").And.NotContain("detalle interno");
        mediador.RespuestaRequisitos = leer;
        await cut.FindAll("[data-pieza=requisitos-del-alta] button").Single().ClickAsync(new MouseEventArgs());

        cut.WaitForAssertion(() => cut.Find("[data-grupo=empresa]").TextContent.Should().Contain("2 documentos"), TimeSpan.FromSeconds(5));
    }
}
