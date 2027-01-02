using Bunit;
using CaeManager.Application.Inbound.ContratosAcceso.Queries;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Commands;
using CaeManager.Application.Inbound.TrabajadoresContratistas.Queries.ObtenerTrabajadoresContratistas;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Trabajadores;
using CaeManager.Web.Components.DesignSystem;
using CaeManager.Web.Features.Inbound.TrabajadoresContratistas.Components;
using CaeManager.Web.Features.Inbound.TrabajadoresContratistas.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace CaeManager.Web.Tests;

/// <summary>Alta y corrección desde el listado. La autoridad la comprueba el servidor: aquí solo se ve qué se ofrece y qué se envía.</summary>
public partial class TrabajadoresContratistasPantallaTests
{
    private const string AvisoDocumento = "[data-aviso=documento]";

    private async Task<IRenderedComponent<TrabajadoresContratistas>> ConEscrituraAsync()
    {
        _escritura = true;
        return await CargadaAsync();
    }

    private static TrabajadorContratistaDto Corregible(TrabajadorContratistaDto trabajador, ContratoAccesoDto por, bool admiteAsignar = true) =>
        trabajador with { Puesto = "Montador", Correccion = new(por.Id, Guid.NewGuid(), admiteAsignar) };

    private static Task PulsarAsync(IRenderedComponent<TrabajadoresContratistas> cut, string texto) =>
        cut.FindAll("button").Last(b => b.TextContent.Trim() == texto).ClickAsync(new MouseEventArgs());

    private static async Task EscribirAsync(IRenderedComponent<TrabajadoresContratistas> cut, string etiqueta, string valor)
    {
        var campo = cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == etiqueta).Instance;
        await cut.InvokeAsync(() => campo.ValorChanged.InvokeAsync(valor));
    }

    private static async Task ElegirEmpresaAsync(IRenderedComponent<TrabajadoresContratistas> cut, Guid empresaId)
    {
        var campo = cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Empresa contratista").Instance;
        await cut.InvokeAsync(() => campo.ValorChanged.InvokeAsync(empresaId.ToString()));
    }

    private static CampoSelect ContratoDelAlta(IRenderedComponent<TrabajadoresContratistas> cut) =>
        cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Contrato con el que se da de alta").Instance;

    private static AngleSharp.Dom.IElement Casilla(IRenderedComponent<TrabajadoresContratistas> cut, ContratoAccesoDto contrato) =>
        cut.Find($"label[data-contrato='{contrato.Id}'] input");

    private static Task AbrirAsync(IRenderedComponent<TrabajadoresContratistas> cut, string nombre) =>
        cut.Find($"button[aria-label='Abrir la ficha de {nombre}']").ClickAsync(new MouseEventArgs());

    private static async Task RellenarAsync(IRenderedComponent<TrabajadoresContratistas> cut, string documento = "12345678Z")
    {
        await EscribirAsync(cut, "Nombre", "Diego");
        await EscribirAsync(cut, "Apellidos", "Duarte");
        await EscribirAsync(cut, "DNI, NIE o pasaporte", documento);
    }

    [Fact]
    public async Task Con_la_escritura_apagada_no_se_ofrece_ni_el_alta_ni_la_ficha()
    {
        ConTresTrabajadores();

        var cut = await CargadaAsync();

        cut.Markup.Should().NotContain("Dar de alta Trabajador");
        cut.FindAll("button[aria-label^='Abrir la ficha']").Should().BeEmpty();
        cut.FindComponents<FichaTrabajadorContratistaDrawer>().Should().BeEmpty();
    }

    [Fact]
    public async Task El_alta_envia_los_datos_y_el_unico_contrato_queda_marcado()
    {
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");
        await ElegirEmpresaAsync(cut, OtraEmpresaId);
        Casilla(cut, Este).HasAttribute("checked").Should().BeTrue();
        await RellenarAsync(cut);

        await PulsarAsync(cut, "Dar de alta Trabajador");

        var enviado = _mediador.Escrituras.Should().ContainSingle().Which.Should().BeOfType<DarDeAltaTrabajadorContratistaCommand>().Which;
        enviado.ContratoAccesoId.Should().Be(Este.Id);
        enviado.ContratosDestino.Should().Equal(Este.Id);
        (enviado.Nombre, enviado.Apellidos, enviado.Dni, enviado.Puesto, enviado.TipoContratacion)
            .Should().Be(("Diego", "Duarte", "12345678Z", null, TipoContratacion.CuentaAjena));
        cut.FindComponent<FichaTrabajadorContratistaDrawer>().Instance.Visible.Should().BeFalse();
        _mediador.LecturasDeContratos.Should().Be(2, "tras guardar se vuelve a leer la lista");
    }

    [Fact]
    public async Task Con_varios_contratos_el_alta_sin_asignar_exige_elegir_el_contrato()
    {
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");
        await ElegirEmpresaAsync(cut, EmpresaId);
        cut.FindAll("[data-pieza=contratos-trabajador] input[checked]").Should().BeEmpty();
        await RellenarAsync(cut);

        await PulsarAsync(cut, "Dar de alta Trabajador");
        _mediador.Escrituras.Should().BeEmpty("nadie ha elegido con qué contrato se da de alta");
        cut.Markup.Should().Contain("Marca los contratos en los que entra o elige con cuál se da de alta.");

        await cut.InvokeAsync(() => ContratoDelAlta(cut).ValorChanged.InvokeAsync(Sur.Id.ToString()));
        await PulsarAsync(cut, "Dar de alta Trabajador");

        var enviado = _mediador.Escrituras.Should().ContainSingle().Which.Should().BeOfType<DarDeAltaTrabajadorContratistaCommand>().Which;
        enviado.ContratosDestino.Should().BeEmpty();
        enviado.ContratoAccesoId.Should().Be(Sur.Id);
    }

    [Theory]
    [InlineData("no vigente")]
    [InlineData("participación retirada")]
    [InlineData("cerrado")]
    [InlineData("participación futura")]
    public async Task El_alta_sin_asignar_no_usa_un_contrato_que_no_admite_escritura(string caso)
    {
        using var reloj = RelojDePrueba.FijarDia();
        var noAdmite = caso switch
        {
            "no vigente" => Norte with { FechaInicio = new DateOnly(2098, 1, 1), VigenteHoy = false },
            "cerrado" => Norte with { FechaCierreReal = new DateOnly(2024, 1, 1) },
            "participación futura" => Norte with { Participaciones = [Norte.Participaciones[0] with { FechaAlta = new DateOnly(2098, 1, 1) }] },
            _ => Norte with
            {
                Participaciones = [Norte.Participaciones[0] with { Estado = EstadoParticipacionContrato.Retirada, FechaRetirada = new DateOnly(2024, 1, 1) }]
            },
        };
        _mediador.Contratos = [noAdmite, Sur, Este];
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");
        await ElegirEmpresaAsync(cut, EmpresaId);
        cut.FindAll($"label[data-contrato='{noAdmite.Id}']").Should().BeEmpty();
        await Casilla(cut, Sur).ChangeAsync(new ChangeEventArgs { Value = false });
        cut.FindAll("[data-pieza=contrato-del-alta]").Should().BeEmpty("solo queda un contrato posible");
        await RellenarAsync(cut);

        await PulsarAsync(cut, "Dar de alta Trabajador");

        var enviado = _mediador.Escrituras.Should().ContainSingle().Which.Should().BeOfType<DarDeAltaTrabajadorContratistaCommand>().Which;
        enviado.ContratosDestino.Should().BeEmpty();
        enviado.ContratoAccesoId.Should().Be(Sur.Id);
    }

    [Fact]
    public async Task Tras_el_rechazo_y_la_retirada_solo_se_bloquea_el_contrato_retirado()
    {
        var ana = Corregible(Trabajador("Ana", "Abad", "12345678Z",
            (Norte, EstadoAsignacionTrabajadorContrato.Confirmada), (Sur, EstadoAsignacionTrabajadorContrato.Rechazada)), Norte);
        _mediador.Trabajadores = [ana with
        {
            Asignaciones = ana.Asignaciones.Select(a => a with { Retirada = a.ContratoAccesoId == Sur.Id }).ToList(),
        }];
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");

        Casilla(cut, Norte).HasAttribute("checked").Should().BeTrue();
        Casilla(cut, Sur).HasAttribute("disabled").Should().BeTrue();
        cut.Find($"label[data-contrato='{Sur.Id}']").TextContent.Should().Contain("Solo la Empresa contratista");
    }

    [Fact]
    public async Task Lo_que_rechazo_el_Cliente_se_puede_volver_a_asignar()
    {
        _mediador.Trabajadores = [Corregible(Trabajador("Ana", "Abad", "12345678Z",
            (Norte, EstadoAsignacionTrabajadorContrato.Confirmada), (Sur, EstadoAsignacionTrabajadorContrato.Rechazada)), Norte)];
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        cut.Find($"label[data-contrato='{Sur.Id}']").TextContent.Should().Contain("Rechazado antes");
        await Casilla(cut, Sur).ChangeAsync(new ChangeEventArgs { Value = true });

        await PulsarAsync(cut, "Guardar Trabajador");

        _mediador.Escrituras.Should().ContainSingle().Which.Should().BeOfType<CorregirTrabajadorContratistaCommand>()
            .Which.ContratosDestino.Should().Equal(Sur.Id);
    }

    [Fact]
    public async Task Sin_datos_dice_que_falta_en_cada_campo_y_no_envia_nada()
    {
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");

        await PulsarAsync(cut, "Dar de alta Trabajador");

        cut.Markup.Should().Contain("Elige la Empresa contratista.").And.Contain("Escribe el nombre.").And.Contain("Escribe los apellidos.");
        _mediador.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_documento_que_ya_esta_en_la_lista_se_dice_con_su_nombre()
    {
        ConTresTrabajadores();
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");
        await ElegirEmpresaAsync(cut, EmpresaId);
        await RellenarAsync(cut, "12345678-z");

        await PulsarAsync(cut, "Dar de alta Trabajador");

        cut.Markup.Should().Contain("Ya está dado de alta: Ana Abad.");
        _mediador.Escrituras.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_contrato_con_el_Centro_de_baja_no_se_ofrece_ni_al_dar_de_alta_ni_al_corregir()
    {
        _mediador.ConCentroDeBaja.UnionWith([Norte.Id, Este.Id]);
        _mediador.Trabajadores = [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Sur, EstadoAsignacionTrabajadorContrato.Confirmada)), Sur)];
        var cut = await ConEscrituraAsync();

        await AbrirAsync(cut, "Ana Abad");
        cut.FindAll($"label[data-contrato='{Norte.Id}']").Should().BeEmpty();
        await PulsarAsync(cut, "Cancelar");

        await PulsarAsync(cut, "Dar de alta Trabajador");
        cut.FindComponents<CampoSelect>().Single(c => c.Instance.Etiqueta == "Empresa contratista")
            .FindAll("option").Select(o => o.GetAttribute("value")).Should().Equal(["", EmpresaId.ToString()], "la otra solo tiene un Centro de baja");
        await ElegirEmpresaAsync(cut, EmpresaId);
        cut.FindAll("[data-pieza=contratos-trabajador] label").Should().ContainSingle().Which.GetAttribute("data-contrato").Should().Be(Sur.Id.ToString());
    }

    /// <summary>Quien ya estaba en ese contrato se sigue viendo y se puede corregir: solo no se le vuelve a asignar.</summary>
    [Theory]
    [InlineData(EstadoAsignacionTrabajadorContrato.Confirmada, "Ya asignado")]
    [InlineData(EstadoAsignacionTrabajadorContrato.Rechazada, "Centro de baja")]
    public async Task Quien_ya_estaba_en_un_Centro_de_baja_se_corrige_y_no_se_vuelve_a_asignar(EstadoAsignacionTrabajadorContrato estado, string detalle)
    {
        _mediador.ConCentroDeBaja.Add(Norte.Id);
        _mediador.Trabajadores = [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, estado)), Norte)];
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");

        Casilla(cut, Norte).HasAttribute("disabled").Should().BeTrue();
        cut.Find($"label[data-contrato='{Norte.Id}']").TextContent.Should().Contain(detalle);
        await EscribirAsync(cut, "Nombre", "Anabel");
        await PulsarAsync(cut, "Guardar Trabajador");

        _mediador.Escrituras.Should().ContainSingle().Which.Should().BeOfType<CorregirTrabajadorContratistaCommand>()
            .Which.ContratosDestino.Should().BeEmpty();
    }

    [Theory]
    [InlineData("es-ES", "El Centro de uno de los contratos elegidos está de baja y no admite Trabajadores nuevos.")]
    [InlineData("ca-ES", "El Centre d’un dels contractes triats està de baixa i no admet Treballadors nous.")]
    public async Task Si_el_Centro_se_da_de_baja_con_la_ficha_abierta_el_aviso_sale_en_el_idioma_de_la_pantalla(string idioma, string aviso)
    {
        _mediador.Trabajadores = [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        _mediador.AlEscribir = () => Result.Fallo<ResultadoEscrituraTrabajadorContratista>(EscrituraTrabajadorContratistaErrores.CentroDeBaja);
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        await EscribirAsync(cut, "Nombre", "Anabel");
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new(idioma);
            await PulsarAsync(cut, "Guardar Trabajador");
            cut.Markup.Should().Contain(aviso);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta is "Nombre" or "Nom").Instance.Valor.Should().Be("Anabel");
        cut.FindAll("button").Should().Contain(b => b.TextContent.Trim() == "Recargar lista" || b.TextContent.Trim() == "Recarregar llista");
    }

    [Fact]
    public async Task Un_contrato_lleno_no_se_puede_marcar_y_se_explica()
    {
        var lleno = Norte with { CupoTrabajadores = 1 };
        _mediador.Contratos = [lleno, Sur, Este];
        ConTresTrabajadores();
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");
        await ElegirEmpresaAsync(cut, EmpresaId);

        Casilla(cut, lleno).HasAttribute("disabled").Should().BeTrue();
        Casilla(cut, Sur).HasAttribute("disabled").Should().BeFalse();
        cut.Markup.Should().Contain("Límite alcanzado en Planta Norte. Puedes dar de alta al Trabajador, pero no asignarlo");
    }

    [Fact]
    public async Task Con_Trabajadores_de_subcontratistas_se_dice_el_limite_sin_cuenta_y_decide_la_base()
    {
        var conSubcontratista = Norte with
        {
            CupoTrabajadores = 1,
            Participaciones =
            [
                .. Norte.Participaciones,
                new(Guid.NewGuid(), Guid.NewGuid(), EstadoParticipacionContrato.Activa, new DateOnly(2020, 1, 1), null)
                {
                    ParticipacionPadreId = Norte.Participaciones[0].Id, NivelSubcontratacion = 1
                }
            ]
        };
        _mediador.Contratos = [conSubcontratista, Sur, Este];
        ConTresTrabajadores();
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");
        await ElegirEmpresaAsync(cut, EmpresaId);

        Casilla(cut, conSubcontratista).HasAttribute("disabled").Should().BeFalse();
        cut.Find($"label[data-contrato='{conSubcontratista.Id}']").TextContent.Should().Contain("Límite: 1 Trabajadores");
        cut.Markup.Should().NotContain("Límite alcanzado");
    }

    [Fact]
    public async Task Sin_ningun_contrato_activo_y_vinculado_no_hay_formulario()
    {
        _mediador.Contratos = [Norte with { Vinculado = false }, Sur with { Estado = EstadoContratoAcceso.Finalizado }];
        var cut = await ConEscrituraAsync();

        await PulsarAsync(cut, "Dar de alta Trabajador");

        cut.Markup.Should().Contain("No hay contratos de acceso activos");
        cut.FindComponents<CampoTexto>().Should().NotContain(c => c.Instance.Etiqueta == "Nombre");
    }

    [Fact]
    public async Task La_correccion_envia_la_version_y_el_contrato_leidos_y_solo_los_destinos_nuevos()
    {
        var ana = Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte);
        _mediador.Trabajadores = [ana];
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        Casilla(cut, Norte).HasAttribute("disabled").Should().BeTrue("ya está asignado");
        await EscribirAsync(cut, "Puesto de trabajo (opcional)", "Soldadora");
        await Casilla(cut, Sur).ChangeAsync(new ChangeEventArgs { Value = true });

        await PulsarAsync(cut, "Guardar Trabajador");

        _mediador.Escrituras.Should().ContainSingle().Which.Should().BeEquivalentTo(new CorregirTrabajadorContratistaCommand(
            Norte.Id, ana.TrabajadorId, ana.Correccion!.Version, "Ana", "Abad", "12345678Z", "Soldadora", [Sur.Id]));
    }

    [Fact]
    public async Task Un_pasaporte_antiguo_con_espacios_no_cambia_al_normalizarlo()
    {
        _mediador.Trabajadores = [Corregible(Trabajador("Ana", "Abad", "ab 123.45", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        await EscribirAsync(cut, "DNI, NIE o pasaporte", "AB12345");
        cut.FindAll(AvisoDocumento).Should().BeEmpty();
        await EscribirAsync(cut, "DNI, NIE o pasaporte", "AB12346");
        cut.FindAll(AvisoDocumento).Should().ContainSingle();
    }

    [Fact]
    public async Task El_aviso_de_credenciales_sale_al_cambiar_el_documento_y_no_por_su_formato()
    {
        _mediador.Trabajadores = [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        cut.FindAll(AvisoDocumento).Should().BeEmpty();

        await EscribirAsync(cut, "DNI, NIE o pasaporte", "12345678-z");
        cut.FindAll(AvisoDocumento).Should().BeEmpty("es el mismo documento");

        await EscribirAsync(cut, "DNI, NIE o pasaporte", "X1234567L");
        cut.Find(AvisoDocumento).TextContent.Should().Contain("las credenciales de acceso que tenga este Trabajador dejan de valer");
    }

    [Fact]
    public async Task Sin_permiso_de_correccion_la_ficha_es_de_solo_lectura()
    {
        ConTresTrabajadores();
        var cut = await ConEscrituraAsync();

        await AbrirAsync(cut, "Carla Cano");

        cut.Find(".drawer-cuerpo").TextContent.Should().Contain("No puedes corregir a este Trabajador.").And.Contain("Rechazado antes")
            .And.NotContain("Sin puesto", "sin poder leer sus datos no se sabe si tiene puesto");
        Casilla(cut, Sur).HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Guardar Trabajador");
        cut.FindComponents<CampoTexto>().Should().NotContain(c => c.Instance.Etiqueta == "Nombre");
    }

    [Fact]
    public async Task Un_conflicto_conserva_lo_escrito_y_ofrece_recargar()
    {
        _mediador.Trabajadores = [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        _mediador.AlEscribir = () => Result.Fallo<ResultadoEscrituraTrabajadorContratista>(EscrituraTrabajadorContratistaErrores.Conflicto);
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        await EscribirAsync(cut, "Nombre", "Anabel");

        await PulsarAsync(cut, "Guardar Trabajador");

        cut.Markup.Should().Contain("La ficha ha cambiado desde que la abriste.");
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Nombre").Instance.Valor.Should().Be("Anabel");
        await PulsarAsync(cut, "Recargar lista");
        _mediador.LecturasDeContratos.Should().Be(1, "con algo escrito, pregunta antes de cerrar");
        cut.Markup.Should().Contain("¿Descartar cambios?");
        await PulsarAsync(cut, "Descartar cambios");
        _mediador.LecturasDeContratos.Should().Be(2);
    }

    [Theory]
    [InlineData("es-ES", "Recarga la lista antes de volver a guardar.")]
    [InlineData("ca-ES", "Recarrega la llista abans de tornar a desar.")]
    public async Task Un_alta_sin_respuesta_bloquea_incluso_el_guardado_en_cola(string idioma, string motivo)
    {
        _mediador.AlEscribir = () => throw new InvalidOperationException("sin respuesta");
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");
        await ElegirEmpresaAsync(cut, OtraEmpresaId);
        await RellenarAsync(cut);
        var guardar = cut.FindComponent<DrawerFormulario>().Instance.OnGuardar;
        var anterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = new(idioma);
            await PulsarAsync(cut, "Dar de alta Trabajador");
            cut.FindComponent<DrawerFormulario>().Instance.MotivoGuardarDeshabilitado.Should().Be(motivo);
            await cut.InvokeAsync(() => guardar.InvokeAsync());
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = anterior;
        }

        _mediador.Escrituras.Should().ContainSingle().Which.Should().BeOfType<DarDeAltaTrabajadorContratistaCommand>();
        _mediador.LecturasDeContratos.Should().Be(1);
    }

    [Fact]
    public async Task Tras_un_guardado_sin_respuesta_no_se_puede_volver_a_guardar_y_lo_escrito_sigue_a_la_vista()
    {
        _mediador.Trabajadores =
            [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        _mediador.AlEscribir = () => throw new InvalidOperationException("sin respuesta");
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        await EscribirAsync(cut, "Nombre", "Anabel");
        await PulsarAsync(cut, "Guardar Trabajador");
        _mediador.AlEscribir = () => Result.Fallo<ResultadoEscrituraTrabajadorContratista>(EscrituraTrabajadorContratistaErrores.Conflicto);

        var guardar = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar Trabajador");
        guardar.HasAttribute("disabled").Should().BeTrue();
        guardar.GetAttribute("title").Should().Be("Recarga la lista antes de volver a guardar.");
        await guardar.ClickAsync(new MouseEventArgs());

        _mediador.Escrituras.Should().ContainSingle();
        cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Nombre").Instance.Valor.Should().Be("Anabel");
        await PulsarAsync(cut, "Recargar lista");
        _mediador.LecturasDeContratos.Should().Be(1, "con algo escrito, pregunta antes de cerrar");
        cut.Markup.Should().Contain("¿Descartar cambios?");
        await PulsarAsync(cut, "Descartar cambios");
        _mediador.LecturasDeContratos.Should().Be(2);

        await AbrirAsync(cut, "Ana Abad");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar Trabajador").HasAttribute("disabled")
            .Should().BeFalse("con la lista leída de nuevo se puede guardar");
    }

    [Theory]
    [InlineData("Recargar lista")]
    [InlineData("Cancelar")]
    public async Task Si_la_recarga_tambien_falla_se_sale_con_Reintentar_y_se_puede_volver_a_guardar(string salida)
    {
        _mediador.Trabajadores =
            [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        _mediador.AlEscribir = () => throw new InvalidOperationException("sin respuesta");
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        await PulsarAsync(cut, "Guardar Trabajador");
        _mediador.FallaLectura = true;

        await PulsarAsync(cut, salida);

        cut.FindAll("button").Any(b => b.TextContent.Trim() is "Guardar Trabajador" or "Dar de alta Trabajador").Should().BeFalse();
        await PulsarAsync(cut, "Reintentar");
        cut.FindAll("button").Any(b => b.TextContent.Trim() == "Reintentar").Should().BeTrue();
        _mediador.FallaLectura = false;
        await PulsarAsync(cut, "Reintentar");
        await AbrirAsync(cut, "Ana Abad");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar Trabajador").HasAttribute("disabled").Should().BeFalse();
        _mediador.LecturasDeContratos.Should().Be(4);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mientras_se_guarda_el_alta_no_se_admiten_cambios_que_el_cierre_perderia(bool exito)
    {
        if (!exito)
            _mediador.AlEscribir = () => Result.Fallo<ResultadoEscrituraTrabajadorContratista>(EscrituraTrabajadorContratistaErrores.Conflicto);
        var espera = _mediador.Espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await ConEscrituraAsync();
        await PulsarAsync(cut, "Dar de alta Trabajador");
        await ElegirEmpresaAsync(cut, OtraEmpresaId);
        await RellenarAsync(cut);
        var guardado = PulsarAsync(cut, "Dar de alta Trabajador");
        try
        {
            await _mediador.EscrituraIniciada.Task.WaitAsync(Plazo);
            await cut.WaitForAssertionAsync(() =>
                cut.FindAll(".drawer-cuerpo input, .drawer-cuerpo select").Should().NotBeEmpty()
                    .And.OnlyContain(c => c.HasAttribute("disabled")), Plazo);
            // Una pulsación enviada antes de recibir el nuevo pintado llega al manejador de la ficha.
            await EscribirAsync(cut, "Nombre", "Daniel");
            cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Nombre").Instance.Valor.Should().Be("Diego");
            Casilla(cut, Este).HasAttribute("checked").Should().BeTrue();
        }
        finally
        {
            espera.TrySetResult();
        }
        await guardado.WaitAsync(Plazo);
        var enviado = _mediador.Escrituras.Should().ContainSingle().Which.Should().BeOfType<DarDeAltaTrabajadorContratistaCommand>().Which;
        enviado.Nombre.Should().Be("Diego");
        enviado.ContratosDestino.Should().Equal(Este.Id);
        cut.FindComponent<FichaTrabajadorContratistaDrawer>().Instance.Visible.Should().Be(!exito);
        if (!exito)
        {
            Casilla(cut, Este).HasAttribute("disabled").Should().BeFalse();
            await EscribirAsync(cut, "Nombre", "Daniel");
            cut.FindComponents<CampoTexto>().Single(c => c.Instance.Etiqueta == "Nombre").Instance.Valor.Should().Be("Daniel");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cerrar_sin_esperar_impide_reutilizar_la_ficha_hasta_releer_la_lista(bool pierdeRespuesta)
    {
        _mediador.Trabajadores =
            [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        if (pierdeRespuesta)
            _mediador.AlEscribir = () => throw new InvalidOperationException("sin respuesta");
        var espera = _mediador.Espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        var guardado = cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar Trabajador").ClickAsync(new MouseEventArgs());
        try
        {
            await _mediador.EscrituraIniciada.Task.WaitAsync(Plazo);
            await cut.InvokeAsync(() => cut.FindComponent<DrawerFormulario>().Instance.VisibleChanged.InvokeAsync(false));
            var abrir = cut.Find("button[aria-label='Abrir la ficha de Ana Abad']");
            abrir.HasAttribute("disabled").Should().BeTrue();
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Dar de alta Trabajador")
                .HasAttribute("disabled").Should().BeTrue();
            // Un clic en cola puede llegar cuando el navegador aún no había deshabilitado la fila.
            abrir.RemoveAttribute("disabled");
            await abrir.ClickAsync(new MouseEventArgs());
            cut.FindComponent<FichaTrabajadorContratistaDrawer>().Instance.Visible.Should().BeFalse();
            _mediador.LecturasDeContratos.Should().Be(1);
        }
        finally
        {
            espera.TrySetResult();
        }
        await guardado.WaitAsync(Plazo);
        _mediador.Escrituras.Should().ContainSingle();
        _mediador.LecturasDeContratos.Should().Be(2);
        await AbrirAsync(cut, "Ana Abad");
        cut.FindAll("button").Last(b => b.TextContent.Trim() == "Guardar Trabajador").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public async Task Cerrar_tras_un_guardado_sin_respuesta_lee_la_lista_otra_vez()
    {
        _mediador.Trabajadores =
            [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        _mediador.AlEscribir = () => throw new InvalidOperationException("sin respuesta");
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");
        await PulsarAsync(cut, "Guardar Trabajador");

        await PulsarAsync(cut, "Cancelar");

        _mediador.LecturasDeContratos.Should().Be(2);
    }

    [Fact]
    public async Task Un_fallo_inesperado_no_ensena_el_detalle_ni_afirma_que_no_se_guardo()
    {
        _mediador.Trabajadores = [Corregible(Trabajador("Ana", "Abad", "12345678Z", (Norte, EstadoAsignacionTrabajadorContrato.Confirmada)), Norte)];
        _mediador.AlEscribir = () => throw new InvalidOperationException("detalle interno");
        var cut = await ConEscrituraAsync();
        await AbrirAsync(cut, "Ana Abad");

        await PulsarAsync(cut, "Guardar Trabajador");

        cut.Markup.Should().Contain("No sabemos si se ha guardado.").And.NotContain("detalle interno");
    }

    [Fact]
    public async Task Un_alta_propia_sin_asignar_se_distingue_de_una_rechazada_y_dice_su_Empresa_contratista()
    {
        _mediador.Trabajadores =
        [
            new TrabajadorContratistaDto(Guid.NewGuid(), OtraEmpresaId, "Diego", "Duarte", "12345678Z", []) with { Correccion = new(Este.Id, Guid.NewGuid(), true) },
        ];

        var cut = await ConEscrituraAsync();

        cut.Find("tbody tr").TextContent.Should().Contain("Andamios Ebro S.L.").And.Contain("Sin asignar").And.NotContain("Rechazado");
    }
}
