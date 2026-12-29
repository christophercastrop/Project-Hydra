using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ImportarEmpresasContratistas;
using CaeManager.Domain.Common;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Importacion;
using CaeManager.Infrastructure.Inbound.Importacion;
using CaeManager.Web.Features.Inbound.ContratosAcceso;
using CaeManager.Web.Features.Inbound.ContratosAcceso.Recursos;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Web.Tests.Inbound.ContratosAcceso;

/// <summary>
/// Importación masiva de Empresas contratistas desde un .xlsx (IN-34, parte 2): qué filas saca el lector y con qué número, cuándo
/// rechaza el fichero entero, y los controles de la frontera del endpoint (roles de escritura, antifalsificación, límite de
/// frecuencia, tope del cuerpo, capacidad y autoridad antes del análisis, huecos por Tenant propietario) con las respuestas
/// de cada desenlace del comando.
/// </summary>
public class ImportacionEmpresasContratistasTests
{
    private const string CifLibre = "B10380186";

    private static MemoryStream Libro(Action<IXLWorksheet> rellenar)
    {
        using var libro = new XLWorkbook();
        rellenar(libro.Worksheets.Add("Empresas"));
        var memoria = new MemoryStream();
        libro.SaveAs(memoria);
        memoria.Position = 0;
        return memoria;
    }

    // --- Lector ---

    [Fact]
    public void Lee_las_filas_con_su_numero_reconoce_la_cabecera_en_cualquier_orden_y_solo_salta_las_filas_sin_datos()
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "Notas";
            hoja.Cell(1, 2).Value = "  RAZON   social ";
            hoja.Cell(1, 3).Value = "CIF / NIF";
            hoja.Cell(2, 2).Value = "Montajes Moncayo S.L.";
            hoja.Cell(2, 3).Value = $" {CifLibre} ";
            hoja.Cell(3, 1).Value = "solo una nota, sin datos en las dos columnas";
            hoja.Cell(5, 3).Value = "B10380194";
            hoja.Cell(6, 2).Value = new string('x', 5_000);
        });

        var filas = new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        filas.Should().Equal(
            new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes Moncayo S.L."),
            new FilaEmpresaContratistaAImportar(5, "B10380194", null),
            new FilaEmpresaContratistaAImportar(6, null, new string('x', ClosedXmlLectorEmpresasContratistas.TopeCaracteresPorCelda)));
    }

    [Fact]
    public void Tambien_llega_al_informe_una_fila_con_solo_actividad_o_prevencion()
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "CIF";
            hoja.Cell(1, 2).Value = "Razón social";
            hoja.Cell(1, 3).Value = "CNAE";
            hoja.Cell(1, 4).Value = "Organizacion SPA";
            hoja.Cell(3, 3).Value = "43.21";
            hoja.Cell(6, 4).Value = "Prevención Norte";
        });

        var filas = new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        filas.Should().Equal(
            new FilaEmpresaContratistaAImportar(3, null, null, "43.21", null),
            new FilaEmpresaContratistaAImportar(6, null, null, null, "Prevención Norte"));
    }

    [Fact]
    public void Un_fichero_sin_las_dos_columnas_se_rechaza_entero()
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "CIF";
            hoja.Cell(1, 2).Value = "Nombre";
            hoja.Cell(2, 1).Value = CifLibre;
        });

        var leer = () => new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        leer.Should().Throw<ArchivoRechazadoException>().WithMessage("*«CIF» y «Razón social»*");
    }

    [Fact]
    public void Mas_filas_que_el_tope_de_la_importacion_rechazan_el_fichero_entero()
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "CIF";
            hoja.Cell(1, 2).Value = "Razón social";
            for (var fila = 2; fila <= ImportarEmpresasContratistasCommand.MaximoFilas + 2; fila++)
                hoja.Cell(fila, 1).Value = CifLibre;
        });

        var leer = () => new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        leer.Should().Throw<ArchivoRechazadoException>().WithMessage("*1000 filas*");
    }

    [Fact]
    public void Un_fichero_que_no_es_un_xlsx_lo_rechaza_la_inspeccion_antes_de_abrirlo()
    {
        using var archivo = new MemoryStream("CIF;Razón social"u8.ToArray());

        var leer = () => new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        leer.Should().Throw<ArchivoRechazadoException>();
    }

    [Fact]
    public void Una_cabecera_repetida_rechaza_el_fichero_entero()
    {
        using var archivo = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "CIF";
            hoja.Cell(1, 2).Value = "Razón social";
            hoja.Cell(1, 3).Value = "NIF";
            hoja.Cell(2, 1).Value = CifLibre;
        });

        var leer = () => new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        leer.Should().Throw<ArchivoRechazadoException>().WithMessage("*más de una vez*");
    }

    [Fact]
    public void Lee_la_primera_hoja_visible_y_no_una_oculta_que_vaya_delante()
    {
        using var libro = new XLWorkbook();
        var oculta = libro.Worksheets.Add("Oculta");
        oculta.Cell(1, 1).Value = "CIF";
        oculta.Cell(1, 2).Value = "Razón social";
        oculta.Cell(2, 1).Value = "B10380194";
        oculta.Visibility = XLWorksheetVisibility.Hidden;
        var visible = libro.Worksheets.Add("Empresas");
        visible.Cell(1, 1).Value = "CIF";
        visible.Cell(1, 2).Value = "Razón social";
        visible.Cell(2, 1).Value = CifLibre;
        using var archivo = new MemoryStream();
        libro.SaveAs(archivo);
        archivo.Position = 0;

        var filas = new ClosedXmlLectorEmpresasContratistas().Leer(archivo);

        filas.Should().Equal(new FilaEmpresaContratistaAImportar(2, CifLibre, null));
    }

    // --- Endpoint: metadatos ---

    [Theory]
    [InlineData(Roles.Administrador, true)]
    [InlineData(Roles.DireccionCae, true)]
    [InlineData(Roles.CoordinadorCae, true)]
    [InlineData(Roles.GestorCae, false)]
    [InlineData(Roles.Consulta, false)]
    [InlineData(Roles.ControlAcceso, false)]
    [InlineData(Roles.Cliente, false)]
    public async Task El_endpoint_exige_un_rol_de_carga_masiva_el_token_antifalsificacion_el_limite_y_el_tope_del_cuerpo(string rol, bool admitido)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IMediator>(new MediadorFalso(_ => throw new InvalidOperationException()));
        builder.Services.AddSingleton<ILectorEmpresasContratistasXlsx>(new ClosedXmlLectorEmpresasContratistas());
        builder.Services.AddSingleton<ITenantActual>(new TenantFijo(Guid.NewGuid()));
        var usuarioActual = new UsuarioConPapel(Roles.CoordinadorCae, PapelActivo.Inbound);
        builder.Services.AddSingleton<ICurrentUserService>(usuarioActual);
        builder.Services.AddSingleton<IAutorizacionInbound>(new AutorizacionInbound(usuarioActual));
        builder.Services.AddSingleton<IAutorizacionEscrituraEfectiva>(new AutoridadDeCargaMasiva(AutoridadCargaMasiva.Acotada));
        builder.Services.AddSingleton(Limitador());
        builder.Services.AddSingleton<IStringLocalizer<TextosImportacionEmpresasContratistas>>(new TextosQueDevuelvenLaClave());
        await using var app = builder.Build();
        app.MapImportacionEmpresasContratistasEndpoints();
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Should().ContainSingle().Subject;
        var autorizacion = new ServiceCollection().AddLogging().AddAuthorizationCore().BuildServiceProvider()
            .GetRequiredService<IAuthorizationService>();
        var usuario = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, rol)], "Prueba"));

        endpoint.RoutePattern.RawText.Should().Be(ImportacionEmpresasContratistasEndpoints.Ruta);
        endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Should().Equal("POST");
        var politica = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>().Should().ContainSingle().Subject;
        (await autorizacion.AuthorizeAsync(usuario, null, politica)).Succeeded.Should().Be(admitido);
        endpoint.Metadata.Should().NotContain(m => m is IAllowAnonymous);
        endpoint.Metadata.GetMetadata<IAntiforgeryMetadata>().Should().NotBeNull()
            .And.Subject.As<IAntiforgeryMetadata>().RequiresValidation.Should().BeTrue();
        endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()!.PolicyName
            .Should().Be(ImportacionEmpresasContratistasEndpoints.PoliticaLimite);
        endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()!.MaxRequestBodySize
            .Should().Be(ImportacionEmpresasContratistasEndpoints.TamanoMaximoCuerpo);
    }

    [Fact]
    public void El_limite_de_frecuencia_reparte_por_usuario_y_sin_usuario_por_IP()
    {
        static HttpContext Contexto(string? usuario, string ip)
        {
            var contexto = new DefaultHttpContext();
            contexto.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            if (usuario is not null)
                contexto.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, usuario)], "Prueba"));
            return contexto;
        }

        var mismoUsuarioOtraIp = ImportacionEmpresasContratistasEndpoints.Particion(Contexto("u1", "10.0.0.2"), 5).PartitionKey;
        ImportacionEmpresasContratistasEndpoints.Particion(Contexto("u1", "10.0.0.1"), 5).PartitionKey.Should().Be(mismoUsuarioOtraIp);
        ImportacionEmpresasContratistasEndpoints.Particion(Contexto("u2", "10.0.0.1"), 5).PartitionKey.Should().NotBe(mismoUsuarioOtraIp);
        ImportacionEmpresasContratistasEndpoints.Particion(Contexto(null, "10.0.0.1"), 5).PartitionKey.Should().Contain("10.0.0.1");
    }

    // --- Endpoint: desenlaces ---

    private static LimitadorAnalisisImportacion Limitador() =>
        new(Options.Create(new OpcionesLimitesImportacion { AnalisisConcurrentes = 1, EsperaSegundos = 0 }));

    private static IFormFile Fichero(Stream contenido) => new FormFile(contenido, 0, contenido.Length, "archivo", "empresas.xlsx");

    private static MemoryStream LibroValido() => Libro(hoja =>
    {
        hoja.Cell(1, 1).Value = "CIF";
        hoja.Cell(1, 2).Value = "Razón social";
        hoja.Cell(2, 1).Value = CifLibre;
        hoja.Cell(2, 2).Value = "Montajes Moncayo S.L.";
        hoja.Cell(1, 3).Value = "Organización SPA";
        hoja.Cell(1, 4).Value = "CNAE";
        hoja.Cell(2, 3).Value = "Prevención Norte";
        hoja.Cell(2, 4).Value = "43.21";
    });

    private static Task<IResult> ImportarAsync(
        IFormFile archivo, MediadorFalso mediador, LimitadorAnalisisImportacion? limitador = null,
        ILectorEmpresasContratistasXlsx? lector = null, ITenantActual? tenant = null,
        UsuarioConPapel? usuarioActual = null, AutoridadCargaMasiva autoridad = AutoridadCargaMasiva.Acotada,
        IAutorizacionInbound? autorizacionInbound = null)
    {
        usuarioActual ??= new UsuarioConPapel(Roles.CoordinadorCae, PapelActivo.Inbound);
        return ImportacionEmpresasContratistasEndpoints.ImportarAsync(
            archivo, lector ?? new ClosedXmlLectorEmpresasContratistas(), mediador, tenant ?? new TenantFijo(Guid.NewGuid()),
            usuarioActual, autorizacionInbound ?? new AutorizacionInbound(usuarioActual), new AutoridadDeCargaMasiva(autoridad),
            limitador ?? Limitador(), new TextosQueDevuelvenLaClave(), CancellationToken.None);
    }

    [Theory]
    [InlineData(',')]
    [InlineData(';')]
    public async Task Csv_con_cabeceras_reordenadas_conserva_las_omisiones_para_el_informe_de_fila(char separador)
    {
        var csv = $"CNAE;NIF;Organización SPA;Razón social\n;{CifLibre};;Montajes\n43.21;{CifLibre};No tiene SPA;Montajes";
        using var contenido = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(csv.Replace(';', separador)));
        var archivo = new FormFile(contenido, 0, contenido.Length, "archivo", "empresas.csv");
        ImportarEmpresasContratistasCommand? enviado = null;
        var mediador = new MediadorFalso(peticion =>
        {
            enviado = (ImportarEmpresasContratistasCommand)peticion;
            return Result.Exito(new InformeImportacionEmpresasContratistas([]));
        });

        var respuesta = await ImportarAsync(archivo, mediador);

        respuesta.Should().BeOfType<Ok<InformeImportacionEmpresasContratistas>>();
        enviado!.Filas.Should().Equal(
            new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes", null, null),
            new FilaEmpresaContratistaAImportar(3, CifLibre, "Montajes", "43.21", "No tiene SPA"));
    }

    [Fact]
    public async Task Con_capacidad_y_autoridad_lee_el_archivo_y_devuelve_el_informe_del_comando()
    {
        var informe = new InformeImportacionEmpresasContratistas(
            [new FilaImportadaEmpresaContratista(2, CifLibre, ResultadoFilaEmpresaContratista.Creada, Guid.NewGuid(), null)]);
        var lector = new LectorQueRegistraLaLlamada();
        var usuarioActual = new UsuarioConPapel(Roles.CoordinadorCae, PapelActivo.Inbound);
        var autorizacion = new AutorizacionInboundQueRegistraLaCapacidad(new AutorizacionInbound(usuarioActual));
        ImportarEmpresasContratistasCommand? enviado = null;
        var mediador = new MediadorFalso(peticion =>
        {
            enviado = (ImportarEmpresasContratistasCommand)peticion;
            return Result.Exito(informe);
        });
        using var archivo = LibroValido();

        var respuesta = await ImportarAsync(Fichero(archivo), mediador, lector: lector, usuarioActual: usuarioActual,
            autorizacionInbound: autorizacion);

        autorizacion.CapacidadesConsultadas.Should().Equal(CapacidadInbound.GestionarInbound);
        lector.Llamadas.Should().Be(1);
        respuesta.Should().BeOfType<Ok<InformeImportacionEmpresasContratistas>>().Which.Value.Should().BeSameAs(informe);
        enviado!.Filas.Should().Equal(new FilaEmpresaContratistaAImportar(2, CifLibre, "Montajes Moncayo S.L.", "43.21", "Prevención Norte"));
    }

    [Theory]
    [InlineData(Roles.CoordinadorCae, PapelActivo.Outbound, AutoridadCargaMasiva.Acotada, false)]
    [InlineData(Roles.CoordinadorCae, PapelActivo.Outbound, AutoridadCargaMasiva.Acotada, true)]
    [InlineData(Roles.CoordinadorCae, PapelActivo.OperacionQueYaNoAutoriza, AutoridadCargaMasiva.Acotada, false)]
    [InlineData(Roles.CoordinadorCae, PapelActivo.OperacionQueYaNoAutoriza, AutoridadCargaMasiva.Acotada, true)]
    // El doble de autoridad admite la carga del rol Consulta para que solo GestionarInbound pueda impedir la lectura.
    [InlineData(Roles.Consulta, PapelActivo.Inbound, AutoridadCargaMasiva.Acotada, false)]
    [InlineData(Roles.Consulta, PapelActivo.Inbound, AutoridadCargaMasiva.Acotada, true)]
    [InlineData(Roles.GestorCae, PapelActivo.Inbound, AutoridadCargaMasiva.Ninguna, false)]
    [InlineData(Roles.GestorCae, PapelActivo.Inbound, AutoridadCargaMasiva.Ninguna, true)]
    public async Task Sin_papel_valido_capacidad_o_autoridad_devuelve_la_denegacion_sin_leer_el_archivo(
        string rol, PapelActivo papel, AutoridadCargaMasiva autoridad, bool cupoOcupado)
    {
        var mensaje = papel switch
        {
            PapelActivo.Outbound => "Esta acción es de Valida y estás trabajando en Acredita. Cambia a Valida en el selector.",
            PapelActivo.OperacionQueYaNoAutoriza =>
                "La operación con la que trabajas en esta organización ya no está vigente. Vuelve a elegirla en el selector.",
            _ when rol == Roles.Consulta => AutorizacionInboundErrores.SinCapacidad.Mensaje,
            _ => ImportarEmpresasContratistasCommandHandler.SinAutoridadCargaMasiva.Mensaje,
        };
        var enviado = false;
        var mediador = new MediadorFalso(_ =>
        {
            enviado = true;
            return Result.Exito(new InformeImportacionEmpresasContratistas([]));
        });
        var lector = new LectorQueRegistraLaLlamada();
        var usuarioActual = new UsuarioConPapel(rol, papel);
        var tenant = Guid.NewGuid();
        using var limitador = Limitador();
        using var ocupado = cupoOcupado ? await limitador.IntentarEntrarAsync(tenant) : null;
        (ocupado is not null).Should().Be(cupoOcupado);
        using var archivo = LibroValido();

        var respuesta = await ImportarAsync(Fichero(archivo), mediador, limitador, lector, new TenantFijo(tenant),
            usuarioActual, autoridad);

        lector.Llamadas.Should().Be(0);
        enviado.Should().BeFalse();
        var problema = respuesta.Should().BeOfType<ProblemHttpResult>().Subject;
        problema.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problema.ProblemDetails.Detail.Should().Be(mensaje);
    }

    [Theory]
    [InlineData("AutorizacionInbound.SinCapacidad", StatusCodes.Status403Forbidden)]
    [InlineData("ImportacionEmpresasContratistas.SinAutoridadCargaMasiva", StatusCodes.Status403Forbidden)]
    [InlineData("Autorizacion.ComandoInboundFueraDePapel", StatusCodes.Status403Forbidden)]
    [InlineData("Autorizacion.OperacionQueYaNoAutoriza", StatusCodes.Status403Forbidden)]
    [InlineData("Autorizacion.SoloLectura", StatusCodes.Status403Forbidden)]
    [InlineData("Contexto.SeleccionObsoleta", StatusCodes.Status400BadRequest)]
    public async Task Una_denegacion_del_comando_responde_403_y_cualquier_otro_fallo_400(string codigo, int estado)
    {
        var mediador = new MediadorFalso(_ => Result.Fallo<InformeImportacionEmpresasContratistas>(Error.Crear(codigo, "Motivo.")));
        using var archivo = LibroValido();

        var respuesta = await ImportarAsync(Fichero(archivo), mediador);

        respuesta.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(estado);
    }

    [Fact]
    public void Los_codigos_de_denegacion_que_fija_el_test_son_los_del_codigo()
    {
        AutorizacionInboundErrores.SinCapacidad.Codigo.Should().Be("AutorizacionInbound.SinCapacidad");
        ImportarEmpresasContratistasCommandHandler.SinAutoridadCargaMasiva.Codigo
            .Should().Be("ImportacionEmpresasContratistas.SinAutoridadCargaMasiva");
    }

    [Fact]
    public async Task Sin_Tenant_propietario_resuelto_responde_403_y_no_ocupado()
    {
        var mediador = new MediadorFalso(_ => throw new InvalidOperationException("no se debe enviar"));
        using var archivo = LibroValido();

        var respuesta = await ImportarAsync(Fichero(archivo), mediador, tenant: new TenantFijo(null));

        var problema = respuesta.Should().BeOfType<ProblemHttpResult>().Subject;
        problema.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        problema.ProblemDetails.Detail.Should().Be("ErrorSinOrganizacion");
    }

    [Fact]
    public async Task Un_fichero_que_el_lector_no_sabe_abrir_o_que_solo_trae_la_cabecera_responde_400_sin_enviar_el_comando()
    {
        var mediador = new MediadorFalso(_ => throw new InvalidOperationException("no se debe enviar"));
        using var ilegible = LibroValido();
        using var soloCabecera = Libro(hoja =>
        {
            hoja.Cell(1, 1).Value = "CIF";
            hoja.Cell(1, 2).Value = "Razón social";
        });

        var roto = (await ImportarAsync(Fichero(ilegible), mediador, lector: new LectorQueRevienta()))
            .Should().BeOfType<ProblemHttpResult>().Subject;
        var vacio = (await ImportarAsync(Fichero(soloCabecera), mediador)).Should().BeOfType<ProblemHttpResult>().Subject;

        roto.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        roto.ProblemDetails.Detail.Should().Be("ErrorArchivo", "el mensaje de la excepción no sale en la respuesta");
        vacio.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        vacio.ProblemDetails.Detail.Should().Be("ErrorArchivo");
    }

    [Fact]
    public async Task El_hueco_de_analisis_se_suelta_antes_de_enviar_las_altas()
    {
        using var limitador = Limitador();
        var tenant = Guid.NewGuid();
        var libreAlEnviar = false;
        var mediador = new MediadorFalso(_ => Result.Exito(new InformeImportacionEmpresasContratistas([])))
        {
            AlEnviar = async () =>
            {
                // Un solo hueco y sin espera: si la importación lo retuviera durante las altas, aquí no habría ninguno.
                using var otro = await limitador.IntentarEntrarAsync(tenant);
                libreAlEnviar = otro is not null;
            },
        };
        using var archivo = LibroValido();

        var respuesta = await ImportarAsync(Fichero(archivo), mediador, limitador, tenant: new TenantFijo(tenant));

        respuesta.Should().BeOfType<Ok<InformeImportacionEmpresasContratistas>>();
        libreAlEnviar.Should().BeTrue();
    }

    [Fact]
    public void El_rechazo_del_limite_de_frecuencia_apaga_las_paginas_de_estado_para_que_el_429_no_se_reejecute()
    {
        var contexto = new DefaultHttpContext();
        var paginas = new StatusCodePagesFeature();
        contexto.Features.Set<IStatusCodePagesFeature>(paginas);
        using var limitador = new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 1, QueueLimit = 0 });
        using var concesion = limitador.AttemptAcquire();

        var politica = new PoliticaLimiteImportacionEmpresasContratistas(new ConfigurationBuilder().Build());
        politica.OnRejected!(new OnRejectedContext { HttpContext = contexto, Lease = concesion }, CancellationToken.None);

        paginas.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task Un_fichero_vacio_o_rechazado_por_el_lector_responde_400_sin_enviar_el_comando()
    {
        var mediador = new MediadorFalso(_ => throw new InvalidOperationException("no se debe enviar"));
        using var vacio = new MemoryStream();
        using var sinCabecera = Libro(hoja => hoja.Cell(1, 1).Value = "CIF");

        (await ImportarAsync(Fichero(vacio), mediador)).Should().BeOfType<ProblemHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var rechazo = (await ImportarAsync(Fichero(sinCabecera), mediador)).Should().BeOfType<ProblemHttpResult>().Subject;
        rechazo.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        rechazo.ProblemDetails.Detail.Should().Be("ErrorArchivo");
    }

    [Fact]
    public async Task Con_otro_analisis_del_Tenant_en_curso_responde_429_sin_leer_el_fichero()
    {
        var mediador = new MediadorFalso(_ => throw new InvalidOperationException("no se debe enviar"));
        using var limitador = Limitador();
        var tenant = Guid.NewGuid();
        using var ocupado = await limitador.IntentarEntrarAsync(tenant);
        using var archivo = LibroValido();

        var respuesta = await ImportarAsync(Fichero(archivo), mediador, limitador, tenant: new TenantFijo(tenant));

        respuesta.Should().BeOfType<ProblemHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
    }

    private sealed class TextosQueDevuelvenLaClave : IStringLocalizer<TextosImportacionEmpresasContratistas>
    {
        public LocalizedString this[string name] => new(name, name);
        public LocalizedString this[string name, params object[] arguments] => new(name, name);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private sealed class LectorQueRevienta : ILectorEmpresasContratistasXlsx
    {
        public IReadOnlyList<FilaEmpresaContratistaAImportar> Leer(Stream archivo) =>
            throw new InvalidOperationException("detalle interno que no debe salir");
    }

    private sealed class LectorQueRegistraLaLlamada : ILectorEmpresasContratistasXlsx
    {
        private readonly ClosedXmlLectorEmpresasContratistas _lector = new();
        public int Llamadas { get; private set; }

        public IReadOnlyList<FilaEmpresaContratistaAImportar> Leer(Stream archivo)
        {
            Llamadas++;
            return _lector.Leer(archivo);
        }
    }

    private sealed class UsuarioConPapel(string rol, PapelActivo papel) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(Guid.NewGuid());
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
        public Task<PapelActivo> ObtenerPapelActivoAsync() => Task.FromResult(papel);
    }

    private sealed class AutorizacionInboundQueRegistraLaCapacidad(IAutorizacionInbound autorizacion) : IAutorizacionInbound
    {
        public List<CapacidadInbound> CapacidadesConsultadas { get; } = [];

        public Task<bool> TieneAsync(CapacidadInbound capacidad, CancellationToken cancellationToken)
        {
            CapacidadesConsultadas.Add(capacidad);
            return autorizacion.TieneAsync(capacidad, cancellationToken);
        }
    }

    private sealed class AutoridadDeCargaMasiva(AutoridadCargaMasiva autoridad) : IAutorizacionEscrituraEfectiva
    {
        public Task<bool> EsActoDeAdministradorAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(autoridad == AutoridadCargaMasiva.Total);

        public Task<AutoridadCargaMasiva> ObtenerAutoridadCargaMasivaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(autoridad);
    }

    private sealed class TenantFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    private sealed class MediadorFalso(Func<object, object> responder) : IMediator
    {
        /// <summary>Se espera al enviar, antes de responder.</summary>
        public Func<Task>? AlEnviar { get; init; }

        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            if (AlEnviar is not null)
                await AlEnviar();
            return (TResponse)responder(request);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task Publish(object notification, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => throw new NotSupportedException();
    }
}
