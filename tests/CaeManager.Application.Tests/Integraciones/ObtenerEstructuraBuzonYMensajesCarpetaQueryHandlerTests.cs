using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Queries.ObtenerEstructuraBuzon;
using CaeManager.Application.Integraciones.Queries.ObtenerMensajesCarpeta;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Integraciones;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Integraciones;

/// <summary>
/// Regresión del mismo defecto que <c>EnviarMensajeNuevoCommandHandlerTests
/// .No_envia_desde_el_buzon_personal_de_otro_gestor_aunque_se_le_pase_su_Id</c>
/// cierra para el envío: sin <see cref="IAlcanceDatosService.ConexionIntegracionVisibleAsync"/>,
/// estas dos consultas de LECTURA solo comprobaban la cartera de Cliente
/// (<c>ClienteOpcionalVisibleAsync</c>), que un buzón personal ajeno también
/// supera porque su <c>ClienteId</c> es null — igual que el genérico del
/// tenant. Cualquier Gestor CAE con acceso a Comunicaciones podía leer la
/// estructura de carpetas y el historial de mensajes del buzón personal de
/// otro gestor pasando su <c>ConexionIntegracionId</c> a mano (hallazgo Codex
/// 2026-09-12, previo al rediseño Gen 2 del Buzón).
/// </summary>
public class ObtenerEstructuraBuzonYMensajesCarpetaQueryHandlerTests
{
    private static ConexionIntegracion CrearBuzonPersonalDeOtroGestor(
        out ConexionIntegracionRepositorioFalso conexionRepositorio, out CredencialIntegracionRepositorioFalso credencialRepositorio)
    {
        var conexion = new ConexionIntegracion(
            "gestor.otro@ejemplo.local", "Buzón personal", gestorPropietarioId: Guid.NewGuid());
        conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion.Verificada());
        credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        return conexion;
    }

    [Fact]
    public async Task ObtenerEstructuraBuzonQuery_no_lee_las_carpetas_del_buzon_personal_de_otro_gestor()
    {
        var conexion = CrearBuzonPersonalDeOtroGestor(out var conexionRepositorio, out var credencialRepositorio);
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var handler = new ObtenerEstructuraBuzonQueryHandler(
            conexionRepositorio, accesoGraph, graphClient,
            new AlcanceDatosServiceFalso(conexionIntegracionVisible: false));

        var resultado = await handler.Handle(new ObtenerEstructuraBuzonQuery(conexion.Id), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ConexionIntegracion.NoEncontrada");
    }

    [Fact]
    public async Task ObtenerMensajesCarpetaQuery_no_lee_los_mensajes_del_buzon_personal_de_otro_gestor()
    {
        var conexion = CrearBuzonPersonalDeOtroGestor(out var conexionRepositorio, out var credencialRepositorio);
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var handler = new ObtenerMensajesCarpetaQueryHandler(
            conexionRepositorio, accesoGraph, graphClient,
            new AlcanceDatosServiceFalso(conexionIntegracionVisible: false));

        var resultado = await handler.Handle(new ObtenerMensajesCarpetaQuery(conexion.Id, "carpeta-1"), CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("ConexionIntegracion.NoEncontrada");
    }

    [Fact]
    public async Task ObtenerEstructuraBuzonQuery_permite_al_propio_dueno_leer_su_buzon_personal()
    {
        var conexion = CrearBuzonPersonalDeOtroGestor(out var conexionRepositorio, out var credencialRepositorio);
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var handler = new ObtenerEstructuraBuzonQueryHandler(
            conexionRepositorio, accesoGraph, graphClient,
            new AlcanceDatosServiceFalso(conexionIntegracionVisible: true));

        var resultado = await handler.Handle(new ObtenerEstructuraBuzonQuery(conexion.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task ObtenerMensajesCarpetaQuery_permite_al_propio_dueno_leer_su_buzon_personal()
    {
        var conexion = CrearBuzonPersonalDeOtroGestor(out var conexionRepositorio, out var credencialRepositorio);
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var handler = new ObtenerMensajesCarpetaQueryHandler(
            conexionRepositorio, accesoGraph, graphClient,
            new AlcanceDatosServiceFalso(conexionIntegracionVisible: true));

        var resultado = await handler.Handle(new ObtenerMensajesCarpetaQuery(conexion.Id, "carpeta-1"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Al_reintentar_la_segunda_pagina_comprueba_el_ultimo_correo_visto(int cambio)
    {
        var conexion = CrearBuzonPersonalDeOtroGestor(out var conexiones, out var credenciales);
        var ahora = DateTime.UtcNow;
        var correos = Enumerable.Range(1, 26).Select(n => new MensajeResumenGraphDto(
            $"m{n}", "hilo", "Asunto", "origen@ejemplo.test", ahora.AddMinutes(-n), false)).ToList();
        var graph = new Microsoft365GraphClientFalso { MensajesADevolver = correos };
        var handler = new ObtenerMensajesCarpetaQueryHandler(conexiones, new AccesoGraphService(credenciales, graph),
            graph, new AlcanceDatosServiceFalso(conexionIntegracionVisible: true));
        var primera = await handler.Handle(new ObtenerMensajesCarpetaQuery(conexion.Id, "entrada"), CancellationToken.None);
        primera.Valor.Should().HaveCount(25);
        var siguiente = new ObtenerMensajesCarpetaQuery(conexion.Id, "entrada", 2, primera.Valor.Count, primera.Valor[^1].MensajeExternoId);

        graph.ErrorListado = CaeManager.Domain.Common.Error.Crear("Prueba", "Lectura interrumpida");
        (await handler.Handle(siguiente, CancellationToken.None)).Error.Codigo.Should().Be("Prueba");
        graph.ErrorListado = null;
        if (cambio < 0) correos.RemoveAt(0);
        if (cambio > 0) correos.Insert(0, correos[0] with { MensajeExternoId = "nuevo", FechaUtc = ahora });

        var resultado = await handler.Handle(siguiente, CancellationToken.None);

        if (cambio == 0)
            resultado.Valor.Should().ContainSingle().Which.MensajeExternoId.Should().Be("m26");
        else
            resultado.Error.Codigo.Should().Be(ObtenerMensajesCarpetaQuery.CarpetaCambiada);
        graph.ListadosPedidos.Should().Equal(("entrada", 25, 0), ("entrada", 26, 24), ("entrada", 26, 24));
    }

    /// <summary>Un buzón compartido se lee como lo que es: la consulta pasa a Graph el buzón de la Conexión, no el de quien consintió.</summary>
    [Fact]
    public async Task Las_dos_consultas_leen_un_buzon_compartido_por_su_propia_direccion()
    {
        var conexion = ConexionIntegracion.CrearBuzonCompartido(
            "piloto@tenant.com", "Buzón piloto", Guid.NewGuid().ToString(), Guid.NewGuid());
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion.Verificada());
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);

        var estructura = await new ObtenerEstructuraBuzonQueryHandler(
                conexionRepositorio, accesoGraph, graphClient, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerEstructuraBuzonQuery(conexion.Id), CancellationToken.None);
        var mensajes = await new ObtenerMensajesCarpetaQueryHandler(
                conexionRepositorio, accesoGraph, graphClient, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerMensajesCarpetaQuery(conexion.Id, "carpeta-1"), CancellationToken.None);

        estructura.EsExitoso.Should().BeTrue();
        mensajes.EsExitoso.Should().BeTrue();
        graphClient.BuzonesUsados.Should().HaveCount(2)
            .And.OnlyContain(b => b == new BuzonGraph("piloto@tenant.com", true));
    }

    /// <summary>Sin identidad verificada en la ventana, la dirección puede ser hoy otro buzón: ninguna consulta lo lee.</summary>
    [Fact]
    public async Task Las_dos_consultas_no_leen_un_buzon_sin_identidad_verificada()
    {
        var conexion = ConexionIntegracion.CrearBuzonCompartido(
            "piloto@tenant.com", "Buzón piloto", Guid.NewGuid().ToString(), Guid.NewGuid());
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion);
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(new CredencialIntegracionRepositorioFalso(), graphClient);

        var estructura = await new ObtenerEstructuraBuzonQueryHandler(
                conexionRepositorio, accesoGraph, graphClient, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerEstructuraBuzonQuery(conexion.Id), CancellationToken.None);
        var mensajes = await new ObtenerMensajesCarpetaQueryHandler(
                conexionRepositorio, accesoGraph, graphClient, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerMensajesCarpetaQuery(conexion.Id, "carpeta-1"), CancellationToken.None);

        estructura.EsFallido.Should().BeTrue();
        estructura.Error.Codigo.Should().Be(ErroresBuzonSinVerificar.Codigo);
        mensajes.EsFallido.Should().BeTrue();
        mensajes.Error.Codigo.Should().Be(ErroresBuzonSinVerificar.Codigo);
        graphClient.BuzonesUsados.Should().BeEmpty();
    }

    [Fact]
    public async Task ObtenerEstructuraBuzonQuery_sigue_leyendo_el_buzon_general_del_tenant()
    {
        var conexion = new ConexionIntegracion("cae@tenant.com", "Buzón general");
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion.Verificada());
        var credencialRepositorio = new CredencialIntegracionRepositorioFalso();
        credencialRepositorio.Agregar(new CredencialIntegracion(conexion.Id, "refresh-token"));
        var graphClient = new Microsoft365GraphClientFalso();
        var accesoGraph = new AccesoGraphService(credencialRepositorio, graphClient);
        var handler = new ObtenerEstructuraBuzonQueryHandler(
            conexionRepositorio, accesoGraph, graphClient, new AlcanceDatosServiceFalso());

        var resultado = await handler.Handle(new ObtenerEstructuraBuzonQuery(conexion.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
    }

    private static (ConexionIntegracion Conexion, ConexionIntegracionRepositorioFalso Repositorio, Microsoft365GraphClientFalso Graph, AccesoGraphService Acceso) CompartidoVerificado()
    {
        var conexion = ConexionIntegracion.CrearBuzonCompartido(
            "piloto@tenant.com", "Buzón piloto", Guid.NewGuid().ToString(), Guid.NewGuid());
        var conexionRepositorio = new ConexionIntegracionRepositorioFalso();
        conexionRepositorio.Agregar(conexion.Verificada());
        var graphClient = new Microsoft365GraphClientFalso();
        return (conexion, conexionRepositorio, graphClient, new AccesoGraphService(new CredencialIntegracionRepositorioFalso(), graphClient));
    }

    /// <summary>
    /// N: la conexión deja de estar operativa (desconectada o en ConError por otro proceso) mientras se obtiene el token.
    /// Las dos consultas releen la conexión después del token y antes de llamar a Graph, y no leen el buzón.
    /// </summary>
    [Fact]
    public async Task Las_dos_consultas_releen_la_conexion_tras_el_token_y_no_leen_si_ya_no_esta_operativa()
    {
        var (conexion, conexionRepositorio, graphClient, accesoGraph) = CompartidoVerificado();
        conexionRepositorio.NoOperativasEnBase.Add(conexion.Id);

        var estructura = await new ObtenerEstructuraBuzonQueryHandler(
                conexionRepositorio, accesoGraph, graphClient, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerEstructuraBuzonQuery(conexion.Id), CancellationToken.None);
        var mensajes = await new ObtenerMensajesCarpetaQueryHandler(
                conexionRepositorio, accesoGraph, graphClient, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerMensajesCarpetaQuery(conexion.Id, "carpeta-1"), CancellationToken.None);

        estructura.Error.Codigo.Should().Be(ErroresBuzonSinVerificar.Codigo);
        mensajes.Error.Codigo.Should().Be(ErroresBuzonSinVerificar.Codigo);
        conexionRepositorio.VecesReleido.Should().Be(2);
        graphClient.BuzonesUsados.Should().BeEmpty();
        graphClient.ListadosPedidos.Should().BeEmpty();
    }

    /// <summary>N: el listado de carpetas pide las hijas de cada carpeta; la puerta se vuelve a pasar antes de cada petición.</summary>
    [Fact]
    public async Task El_listado_de_carpetas_corta_si_la_conexion_deja_de_estar_operativa_entre_peticiones()
    {
        var (conexion, conexionRepositorio, graphClient, accesoGraph) = CompartidoVerificado();
        graphClient.CarpetasADevolver =
        [
            new CarpetaGraphDto("inbox", "Bandeja de entrada", null, 0, 1),
            new CarpetaGraphDto("archivo", "Archivo", null, 0, 1)
        ];
        conexionRepositorio.AlReleer = vez =>
        {
            if (vez >= 2)
                conexionRepositorio.NoOperativasEnBase.Add(conexion.Id);
        };

        var estructura = await new ObtenerEstructuraBuzonQueryHandler(
                conexionRepositorio, accesoGraph, graphClient, new AlcanceDatosServiceFalso())
            .Handle(new ObtenerEstructuraBuzonQuery(conexion.Id), CancellationToken.None);

        estructura.EsFallido.Should().BeTrue();
        estructura.Error.Codigo.Should().Be(ErroresBuzonSinVerificar.Codigo);
        conexionRepositorio.VecesReleido.Should().Be(2, "una tras el token y la primera puerta entre peticiones");
    }
}