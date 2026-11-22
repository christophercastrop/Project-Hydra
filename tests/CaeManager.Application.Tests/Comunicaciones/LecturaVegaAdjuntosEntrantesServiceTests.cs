using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones.LecturaVega;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CaeManager.Application.Tests.Comunicaciones;

/// <summary>
/// Lectura en segundo plano de los adjuntos de entrada (DN-K, PR 1): las dos puertas antes de la IA, lo que se guarda,
/// la idempotencia y que un fallo de Vega no se propague. El Tenant de la fila lo sella el interceptor desde el Tenant
/// ambiente y lo fija RLS: aquí se prueba que el paso decide con ese Tenant; la fila bajo RLS la prueba
/// <c>LecturaVegaAdjuntoBajoRlsTests</c> (integración, solo CI).
/// </summary>
public class LecturaVegaAdjuntosEntrantesServiceTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly ComunicacionesQueryContextFalso _comunicaciones = new();
    private readonly TiposDocumentoQueryContextFalso _tipos = new();
    private readonly TrabajadoresQueryContextFalso _trabajadores = new();
    private readonly FileStorageServiceFalso _almacen = new();
    private readonly UnitOfWorkFalso _unitOfWork = new();
    private readonly Instruccion _instruccion = new();
    private readonly RouterContado _router = new();
    private bool _activa = true;

    private LecturaVegaAdjuntosEntrantesService Crear()
    {
        var opciones = Options.Create(new ExtraccionDocumentoAdjuntoOptions { Activa = _activa });
        var tenant = new Tenant(_tenant);
        var presupuesto = new PresupuestoMemoriaDocumentos(
            Options.Create(new OpcionesPresupuestoMemoriaDocumentos { MaximoBytes = 1L << 34, EsperaMaxima = TimeSpan.FromMilliseconds(100) }),
            TimeProvider.System);
        var lector = new LectorVegaAdjunto(
            _almacen, presupuesto, _router, opciones, _instruccion, tenant, _tipos, _trabajadores, new EmpresasQueryContextFalso());
        return new LecturaVegaAdjuntosEntrantesService(
            _comunicaciones, lector, new Repositorio(_comunicaciones), _unitOfWork, opciones, _instruccion, tenant,
            NullLogger<LecturaVegaAdjuntosEntrantesService>.Instance);
    }

    private async Task<AdjuntoMensaje> AdjuntoAsync(DireccionMensaje direccion = DireccionMensaje.Entrante)
    {
        var mensaje = new Mensaje(Guid.NewGuid(), direccion, CanalConversacion.Correo, "empresa@example.test", "Adjunto", DateTime.UtcNow);
        var url = await _almacen.GuardarAsync(new MemoryStream([1, 2, 3]), "reconocimiento.pdf");
        var adjunto = mensaje.AgregarAdjunto("reconocimiento.pdf", "application/pdf", 3, url);
        _comunicaciones.ListaMensajes.Add(mensaje);
        _comunicaciones.ListaAdjuntosMensaje.Add(adjunto);
        return adjunto;
    }

    [Fact]
    public async Task Con_Activa_apagada_no_llama_al_router_ni_escribe()
    {
        _activa = false;
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
        _instruccion.Consultas.Should().BeEmpty("Activa se mira antes que Nivel 0 y antes de consultar nada");
    }

    [Fact]
    public async Task Con_Nivel_0_deshabilitado_no_llama_al_router_ni_escribe()
    {
        _instruccion.Habilitada = false;
        await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
    }

    [Fact]
    public async Task Con_todo_encendido_guarda_la_lectura_con_EsCae_confianza_y_dueno_unico_por_DNI()
    {
        var tipo = new TipoDocumento("Reconocimiento médico", 12, true, 0, AmbitoAplicacion.Trabajador);
        _tipos.ListaTiposDocumento.Add(tipo);
        var trabajador = Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "12345678Z");
        _trabajadores.ListaTrabajadores.Add(trabajador);
        _router.Resultado = Result.Exito(Extraccion(90, esCae: true, dni: "12345678-z"));
        var adjunto = await AdjuntoAsync();

        (await Crear().LeerPendientesAsync(default)).Should().Be(1);

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.AdjuntoMensajeId.Should().Be(adjunto.Id);
        lectura.Resultado.Should().Be(ResultadoLecturaVegaAdjunto.Leida);
        lectura.EsCae.Should().BeTrue();
        lectura.Confianza.Should().Be(90);
        lectura.TipoDocumentoPropuestoId.Should().Be(tipo.Id);
        lectura.DuenoTrabajadorId.Should().Be(trabajador.Id);
        lectura.DuenoEmpresaId.Should().BeNull();
        _unitOfWork.VecesGuardado.Should().Be(1);
    }

    [Fact]
    public async Task Dos_trabajadores_con_el_mismo_DNI_dejan_la_lectura_sin_dueno()
    {
        _tipos.ListaTiposDocumento.Add(new TipoDocumento("Reconocimiento médico", 12, true, 0, AmbitoAplicacion.Trabajador));
        _trabajadores.ListaTrabajadores.Add(Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "12345678Z"));
        _trabajadores.ListaTrabajadores.Add(Trabajador.DeEmpresa(Guid.NewGuid(), "Ana", "Pérez", "12345678Z"));
        _router.Resultado = Result.Exito(Extraccion(90, esCae: true, dni: "12345678Z"));
        await AdjuntoAsync();

        await Crear().LeerPendientesAsync(default);

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.DuenoTrabajadorId.Should().BeNull();
        lectura.TieneDuenoUnico.Should().BeFalse();
    }

    [Fact]
    public async Task Por_debajo_de_70_guarda_EsCae_y_confianza_sin_tipo_ni_dueno()
    {
        _router.Resultado = Result.Exito(Extraccion(40, esCae: false, dni: "12345678Z"));
        await AdjuntoAsync();

        await Crear().LeerPendientesAsync(default);

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.EsCae.Should().BeFalse();
        lectura.Confianza.Should().Be(40);
        lectura.TipoDocumentoPropuestoId.Should().BeNull();
        lectura.TieneDuenoUnico.Should().BeFalse();
    }

    [Fact]
    public async Task La_segunda_pasada_no_vuelve_a_leer_ni_a_escribir()
    {
        await AdjuntoAsync();
        var servicio = Crear();

        (await servicio.LeerPendientesAsync(default)).Should().Be(1);
        (await servicio.LeerPendientesAsync(default)).Should().Be(0);

        _router.Llamadas.Should().Be(1);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_fallo_del_router_se_guarda_como_lectura_fallida_sin_propagarse()
    {
        _router.Resultado = Result.Fallo<ExtraccionEstructuradaDto>(Error.Crear("DocumentAI.SinProveedor", "Sin proveedor."));
        var conFallo = await AdjuntoAsync();
        var servicio = Crear();

        await servicio.Invoking(s => s.LeerPendientesAsync(default)).Should().NotThrowAsync();

        var lectura = _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle().Subject;
        lectura.AdjuntoMensajeId.Should().Be(conFallo.Id);
        lectura.Resultado.Should().Be(ResultadoLecturaVegaAdjunto.Fallida);
        lectura.MotivoFallo.Should().Be("DocumentAI.SinProveedor");
    }

    [Fact]
    public async Task Una_excepcion_del_router_se_guarda_como_lectura_fallida_y_la_cancelacion_si_se_propaga()
    {
        _router.Excepcion = new HttpRequestException("caído");
        await AdjuntoAsync();

        await Crear().Invoking(s => s.LeerPendientesAsync(default)).Should().NotThrowAsync();
        _comunicaciones.ListaLecturasVegaAdjunto.Should().ContainSingle()
            .Which.MotivoFallo.Should().Be(LecturaVegaAdjuntosEntrantesService.MotivoExcepcion);

        await AdjuntoAsync();
        using var cancelado = new CancellationTokenSource();
        await cancelado.CancelAsync();
        await Crear().Invoking(s => s.LeerPendientesAsync(cancelado.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Decide_con_el_Tenant_ambiente_y_no_lee_los_adjuntos_que_se_envian()
    {
        await AdjuntoAsync(DireccionMensaje.Saliente);

        (await Crear().LeerPendientesAsync(default)).Should().Be(0);

        _instruccion.Consultas.Should().AllBeEquivalentTo(_tenant).And.NotBeEmpty();
        _router.Llamadas.Should().Be(0);
        _comunicaciones.ListaLecturasVegaAdjunto.Should().BeEmpty();
    }

    private static ExtraccionEstructuradaDto Extraccion(int confianza, bool? esCae, string? dni) =>
        new("Reconocimiento médico", new Dictionary<string, string?> { ["documentoIdentidadTrabajador"] = dni },
            confianza, null, EsDocumentoCae: esCae);

    private sealed class Instruccion : IInstruccionTratamientoIaService
    {
        public bool Habilitada { get; set; } = true;
        public List<Guid> Consultas { get; } = [];

        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default)
        {
            Consultas.Add(tenantId);
            return Task.FromResult(Habilitada);
        }
    }

    private sealed class Tenant(Guid id) : ITenantActual
    {
        public Guid? TenantId => id;
    }

    private sealed class Repositorio(ComunicacionesQueryContextFalso contexto) : ILecturaVegaAdjuntoRepository
    {
        public void Agregar(LecturaVegaAdjunto lectura) => contexto.ListaLecturasVegaAdjunto.Add(lectura);
    }

    private sealed class RouterContado : IDocumentAIRouterService
    {
        public Result<ExtraccionEstructuradaDto> Resultado { get; set; } =
            Result.Exito(new ExtraccionEstructuradaDto(null, new Dictionary<string, string?>(), 80, null, EsDocumentoCae: true));

        public Exception? Excepcion { get; set; }
        public int Llamadas { get; private set; }

        public Task<Result<ExtraccionEstructuradaDto>> ProcesarAsync(
            byte[] contenido, string nombreArchivo, string tipoEsperado, Guid? documentoId = null, CancellationToken cancellationToken = default)
        {
            Llamadas++;
            cancellationToken.ThrowIfCancellationRequested();
            if (Excepcion is not null)
                throw Excepcion;
            return Task.FromResult(Resultado);
        }
    }
}
