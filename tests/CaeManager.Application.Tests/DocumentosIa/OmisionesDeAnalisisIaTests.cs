using CaeManager.Application.Common;
using CaeManager.Application.Cumplimiento;
using CaeManager.Application.Documentos;
using CaeManager.Application.Documentos.Verificacion;
using CaeManager.Application.DocumentosIa;
using CaeManager.Application.DocumentosIa.Common;
using CaeManager.Application.Empresas;
using CaeManager.Application.HerramientasPdf;
using CaeManager.Application.Tests.Common;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.HerramientasPdf;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Trabajadores.Deteccion;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.DocumentosIa;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Notificaciones;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CaeManager.Application.Tests.DocumentosIa;

/// <summary>
/// Un análisis con IA que no llega a hacerse lo dice: el servicio devuelve el motivo, con el que
/// <c>ProcesadorAnalisisDocumentoHostedService</c> descarta el trabajo. Devolver <c>null</c> en esos casos hacía que el
/// trabajo quedara completado y que la persona recibiera la campana de «ya está revisado». Los puertos de archivo, de IA
/// y de escritura fallan si alguien los llama: una omisión no lee ni escribe nada.
/// </summary>
public class OmisionesDeAnalisisIaTests
{
    private static readonly DateOnly Hoy = new(2026, 1, 15);

    private readonly MundoAcreditaciones _mundo = new();
    private readonly EmpresasQueryContextFalso _empresas = new();
    private readonly List<string> _llamadasProhibidas = [];
    private Guid? _tenantId = Guid.NewGuid();
    private bool _tratamientoHabilitado = true;

    private T Prohibido<T>() where T : class => DocumentoDeSaludNoDisparaLecturaIaTests.Prohibicion<T>.Crear(_llamadasProhibidas);

    private TipoDocumento Tipo(AmbitoAplicacion ambito, bool lectura = true, bool funcion = true)
    {
        var tipo = _mundo.Tipo(RequisitoDocumental.Si, ambito);
        tipo.EstablecerLecturaIaActiva(lectura);
        tipo.EstablecerVerificacionIaActiva(funcion);
        tipo.EstablecerDeteccionTrabajadoresActiva(funcion);
        return tipo;
    }

    private Documento Guardado(Documento documento)
    {
        _mundo.DocumentosContexto.ListaDocumentos.Add(documento);
        return documento;
    }

    private Documento DeTrabajador(Guid tipoId, string? archivo = "archivo.pdf") =>
        Guardado(Documento.DeTrabajador(_mundo.Trabajador().Id, tipoId, Hoy, VigenciaDocumento.NoCaduca, archivo));

    private Documento DeEmpresa(Guid tipoId, string? archivo = "archivo.pdf") =>
        Guardado(Documento.DeEmpresa(_mundo.EmpresaId, tipoId, Hoy, VigenciaDocumento.NoCaduca, archivo));

    [Theory]
    [InlineData("sin habilitar", "No consta habilitado")]
    [InlineData("sin Tenant", "No consta habilitado")]
    [InlineData("Documento inexistente", "no hay nada que verificar")]
    [InlineData("Documento de Empresa", "no hay nada que verificar")]
    [InlineData("sin archivo", "no hay nada que verificar")]
    [InlineData("Tipo inexistente", "no tiene activa la lectura con IA o la verificación")]
    [InlineData("lectura desactivada", "no tiene activa la lectura con IA o la verificación")]
    [InlineData("verificación desactivada", "no tiene activa la lectura con IA o la verificación")]
    [InlineData("revisión abierta", "ya tenía una revisión")]
    public async Task La_verificacion_que_no_se_hace_devuelve_su_motivo_sin_leer_ni_escribir(string caso, string motivo)
    {
        var tipo = Tipo(AmbitoAplicacion.Trabajador, lectura: caso != "lectura desactivada", funcion: caso != "verificación desactivada");
        var documento = caso switch
        {
            "Documento inexistente" => Documento.DeTrabajador(Guid.NewGuid(), tipo.Id, Hoy, VigenciaDocumento.NoCaduca, "archivo.pdf"),
            "Documento de Empresa" => DeEmpresa(tipo.Id),
            "sin archivo" => DeTrabajador(tipo.Id, archivo: null),
            "Tipo inexistente" => DeTrabajador(Guid.NewGuid()),
            _ => DeTrabajador(tipo.Id),
        };
        if (caso == "sin habilitar") _tratamientoHabilitado = false;
        if (caso == "sin Tenant") _tenantId = null;
        if (caso == "revisión abierta")
            _mundo.DocumentosContexto.ListaRevisionesIaDocumento.Add(
                RevisionIaDocumento.Crear(documento.Id, 50, null, null, null, null, "Confianza baja (50%)"));

        var servicio = new VerificacionIaDocumentoService(
            _mundo.DocumentosContexto, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto, Prohibido<IEmpresasQueryContext>(),
            Prohibido<IFileStorageService>(), Prohibido<IExtraccionMetadatosDocumentoIaService>(),
            Prohibido<IRevisionIaDocumentoRepository>(),
            new Instruccion(_tratamientoHabilitado), new TenantFijo(_tenantId), Prohibido<ITransaccionDocumentoBloqueado>(),
            Prohibido<IUnitOfWork>(), Prohibido<IPresupuestoMemoriaDocumentos>());

        var resultado = await servicio.ProcesarDocumentoAsync(new EncargoVerificacionIa(documento.Id, DateTime.UtcNow, documento.Version));

        resultado.Should().Contain(motivo);
        resultado!.Length.Should().BeLessThanOrEqualTo(TrabajoAnalisisDocumento.LongitudMaximaMotivoDescarte);
        _llamadasProhibidas.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sin habilitar", "No consta habilitado")]
    [InlineData("sin Tenant", "No consta habilitado")]
    [InlineData("Documento inexistente", "no hay nada que leer")]
    [InlineData("Documento de Trabajador", "no hay nada que leer")]
    [InlineData("sin archivo", "no hay nada que leer")]
    [InlineData("Tipo inexistente", "no tiene activa la lectura con IA o la detección")]
    [InlineData("lectura desactivada", "no tiene activa la lectura con IA o la detección")]
    [InlineData("detección desactivada", "no tiene activa la lectura con IA o la detección")]
    [InlineData("Clientes empresariales desactivados", "Todos los Clientes empresariales vinculados")]
    [InlineData("detección abierta", "ya tenía una detección")]
    public async Task La_deteccion_que_no_se_hace_devuelve_su_motivo_sin_leer_ni_escribir(string caso, string motivo)
    {
        var tipo = Tipo(AmbitoAplicacion.Empresa, lectura: caso != "lectura desactivada", funcion: caso != "detección desactivada");
        var documento = caso switch
        {
            "Documento inexistente" => Documento.DeEmpresa(_mundo.EmpresaId, tipo.Id, Hoy, VigenciaDocumento.NoCaduca, "archivo.pdf"),
            "Documento de Trabajador" => DeTrabajador(tipo.Id),
            "sin archivo" => DeEmpresa(tipo.Id, archivo: null),
            "Tipo inexistente" => DeEmpresa(Guid.NewGuid()),
            _ => DeEmpresa(tipo.Id),
        };
        if (caso == "sin habilitar") _tratamientoHabilitado = false;
        if (caso == "sin Tenant") _tenantId = null;
        if (caso == "Clientes empresariales desactivados")
        {
            VincularCliente(tipo, lecturaActiva: false);
            VincularCliente(tipo, lecturaActiva: false);
        }
        if (caso == "detección abierta")
            _mundo.TrabajadoresContexto.ListaDeteccionesTrabajador.Add(
                DeteccionTrabajador.Nuevo(documento.Id, _mundo.EmpresaId, "Ana", "Pérez", "12345678Z"));

        var servicio = new DeteccionTrabajadoresService(
            _mundo.DocumentosContexto, _empresas, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto,
            Prohibido<IFileStorageService>(), Prohibido<IExtraccionTrabajadoresIaService>(),
            Prohibido<IDeteccionTrabajadorRepository>(), Prohibido<INotificacionUsuarioRepository>(),
            new Instruccion(_tratamientoHabilitado), new TenantFijo(_tenantId), Prohibido<IUnitOfWork>(),
            Prohibido<IPresupuestoMemoriaDocumentos>());

        var resultado = await servicio.ProcesarDocumentoAsync(documento.Id);

        resultado.Should().Contain(motivo);
        resultado!.Length.Should().BeLessThanOrEqualTo(TrabajoAnalisisDocumento.LongitudMaximaMotivoDescarte);
        _llamadasProhibidas.Should().BeEmpty();
    }

    /// <summary>
    /// El control: un listado leído que no trae altas ni bajas es un análisis hecho, no un descarte. Con un Cliente
    /// empresarial que sí tiene activa la lectura entre los vinculados, la detección corre.
    /// </summary>
    [Fact]
    public async Task Una_deteccion_hecha_sin_altas_ni_bajas_no_es_un_descarte()
    {
        var tipo = Tipo(AmbitoAplicacion.Empresa);
        var trabajador = _mundo.Trabajador();
        VincularCliente(tipo, lecturaActiva: false);
        VincularCliente(tipo, lecturaActiva: true);
        var almacen = new FileStorageServiceFalso();
        var documento = DeEmpresa(tipo.Id, await almacen.GuardarAsync(new MemoryStream([1, 2, 3]), "ita.pdf"));
        var extraccion = new ExtraccionFija(new TrabajadorExtraidoDto("Ana", "Pérez", trabajador.Dni!));

        var servicio = new DeteccionTrabajadoresService(
            _mundo.DocumentosContexto, _empresas, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto,
            almacen, extraccion, Prohibido<IDeteccionTrabajadorRepository>(), Prohibido<INotificacionUsuarioRepository>(),
            new Instruccion(true), new TenantFijo(_tenantId), Prohibido<IUnitOfWork>(),
            new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));

        var resultado = await servicio.ProcesarDocumentoAsync(documento.Id);

        resultado.Should().BeNull();
        extraccion.Llamadas.Should().Be(1);
        _llamadasProhibidas.Should().BeEmpty();
    }

    /// <summary>
    /// Un archivo sin texto en ninguna página, o que pasa el límite al leerlo, falla con el tipo que <see cref="SeguimientoReintentosAnalisisIa"/> no
    /// reintenta; cualquier otro fallo de la lectura sigue siendo reintentable.
    /// </summary>
    [Theory]
    [InlineData("DocumentAIRouter.DocumentoSinTexto", EstadoTrabajoAnalisisDocumento.Fallido)]
    [InlineData(ErroresLecturaPdf.LimiteSuperado, EstadoTrabajoAnalisisDocumento.Fallido)]
    [InlineData(ErroresLecturaPdf.PaginasIncompletas, EstadoTrabajoAnalisisDocumento.Fallido)]
    [InlineData("DocumentAIRouter.SinProveedor", EstadoTrabajoAnalisisDocumento.Pendiente)]
    public async Task Solo_la_lectura_sin_texto_deja_el_trabajo_sin_reintentos(string codigo, EstadoTrabajoAnalisisDocumento estado)
    {
        var tipo = Tipo(AmbitoAplicacion.Trabajador);
        var almacen = new FileStorageServiceFalso();
        var documento = DeTrabajador(tipo.Id, await almacen.GuardarAsync(new MemoryStream([1, 2, 3]), "apto.pdf"));
        var servicio = new VerificacionIaDocumentoService(
            _mundo.DocumentosContexto, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto, Prohibido<IEmpresasQueryContext>(),
            almacen, new LecturaFallida(codigo),
            Prohibido<IRevisionIaDocumentoRepository>(),
            new Instruccion(true), new TenantFijo(_tenantId), Prohibido<ITransaccionDocumentoBloqueado>(),
            Prohibido<IUnitOfWork>(),
            new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System));
        var trabajo = new TrabajoAnalisisDocumento(documento.Id, null, TipoAnalisisDocumento.VerificacionIa, documento.Version);

        var fallo = await Assert.ThrowsAnyAsync<Exception>(() => servicio.ProcesarDocumentoAsync(EncargoVerificacionIa.De(trabajo)));
        using var seguimiento = new SeguimientoReintentosAnalisisIa(new AlertaOperativaFalsa());
        seguimiento.AlEmpezarIntento(trabajo.Id);
        seguimiento.RegistrarFallo(trabajo, fallo);

        trabajo.Estado.Should().Be(estado);
        _llamadasProhibidas.Should().BeEmpty();
    }

    /// <summary>Un tope no es un fallo del proveedor: el del Tenant aplaza el análisis y el del Documento lo termina.</summary>
    [Theory]
    [InlineData(LimitesLecturasIa.CodigoTenant, typeof(TopeDiarioLecturasIaException))]
    [InlineData(LimitesLecturasIa.CodigoDocumento, typeof(LimiteLecturasDocumentoException))]
    public async Task Un_tope_de_lecturas_sale_del_analisis_con_su_propio_tipo(string codigo, Type tipoEsperado)
    {
        var almacen = new FileStorageServiceFalso();
        var presupuesto = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);
        var verificado = DeTrabajador(Tipo(AmbitoAplicacion.Trabajador).Id, await almacen.GuardarAsync(new MemoryStream([1, 2, 3]), "apto.pdf"));
        var listado = DeEmpresa(Tipo(AmbitoAplicacion.Empresa).Id, await almacen.GuardarAsync(new MemoryStream([1, 2, 3]), "ita.pdf"));
        var verificacion = new VerificacionIaDocumentoService(
            _mundo.DocumentosContexto, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto, Prohibido<IEmpresasQueryContext>(),
            almacen, new LecturaFallida(codigo),
            Prohibido<IRevisionIaDocumentoRepository>(),
            new Instruccion(true), new TenantFijo(_tenantId), Prohibido<ITransaccionDocumentoBloqueado>(),
            Prohibido<IUnitOfWork>(), presupuesto);
        var extraccion = new ExtraccionFija { Fallo = Error.Crear(codigo, "sin lecturas") };
        var deteccion = new DeteccionTrabajadoresService(
            _mundo.DocumentosContexto, _empresas, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto,
            almacen, extraccion, Prohibido<IDeteccionTrabajadorRepository>(), Prohibido<INotificacionUsuarioRepository>(),
            new Instruccion(true), new TenantFijo(_tenantId), Prohibido<IUnitOfWork>(), presupuesto);

        (await Assert.ThrowsAnyAsync<Exception>(() => verificacion.ProcesarDocumentoAsync(
            new EncargoVerificacionIa(verificado.Id, DateTime.UtcNow, verificado.Version)))).Should().BeOfType(tipoEsperado);
        (await Assert.ThrowsAnyAsync<Exception>(() => deteccion.ProcesarDocumentoAsync(listado.Id))).Should().BeOfType(tipoEsperado);

        extraccion.DocumentoLeido.Should().Be(listado.Id, "sin el Documento no se podrían contar sus lecturas");
        _llamadasProhibidas.Should().BeEmpty();
    }

    /// <summary>Quien no sale en las páginas que faltan sigue trabajando: ni una detección, ni otro intento que daría lo mismo.</summary>
    [Theory]
    [InlineData(ErroresLecturaPdf.PaginasIncompletas)]
    [InlineData(ErroresLecturaPdf.LimiteSuperado)]
    public async Task Un_listado_que_no_se_pudo_leer_entero_no_propone_ninguna_baja_y_no_se_reintenta(string codigo)
    {
        _mundo.Trabajador();
        var almacen = new FileStorageServiceFalso();
        var documento = DeEmpresa(Tipo(AmbitoAplicacion.Empresa).Id, await almacen.GuardarAsync(new MemoryStream([1, 2, 3]), "ita.pdf"));
        var servicio = Deteccion(almacen, new ExtraccionFija { Fallo = Error.Crear(codigo, "No se pudo leer.") }, Presupuesto());
        var trabajo = new TrabajoAnalisisDocumento(documento.Id, null, TipoAnalisisDocumento.DeteccionTrabajadores);

        var fallo = await Assert.ThrowsAnyAsync<Exception>(() => servicio.ProcesarDocumentoAsync(documento.Id));
        using var seguimiento = new SeguimientoReintentosAnalisisIa(new AlertaOperativaFalsa());
        seguimiento.AlEmpezarIntento(trabajo.Id);
        seguimiento.RegistrarFallo(trabajo, fallo);

        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido);
        _llamadasProhibidas.Should().BeEmpty();
    }

    /// <summary>Sin memoria libre no se ha leído nada: sale con su tipo, que quien procesa la cola aplaza sin gastar un intento.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sin_memoria_para_abrir_el_archivo_la_falta_de_memoria_sale_sin_envolver(bool verificacion)
    {
        var almacen = new AlmacenSinMemoria();
        var documento = verificacion ? DeTrabajador(Tipo(AmbitoAplicacion.Trabajador).Id) : DeEmpresa(Tipo(AmbitoAplicacion.Empresa).Id);
        var analizar = verificacion
            ? () => new VerificacionIaDocumentoService(
                _mundo.DocumentosContexto, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto, Prohibido<IEmpresasQueryContext>(),
                almacen, Prohibido<IExtraccionMetadatosDocumentoIaService>(), Prohibido<IRevisionIaDocumentoRepository>(),
                new Instruccion(true), new TenantFijo(_tenantId), Prohibido<ITransaccionDocumentoBloqueado>(),
                Prohibido<IUnitOfWork>(), Presupuesto()).ProcesarDocumentoAsync(
                    new EncargoVerificacionIa(documento.Id, DateTime.UtcNow, documento.Version))
            : (Func<Task>)(() => Deteccion(almacen, new ExtraccionFija(), Presupuesto())
                .ProcesarDocumentoAsync(documento.Id));

        await analizar.Should().ThrowExactlyAsync<PresupuestoMemoriaAgotadoException>();
    }

    /// <summary>
    /// Un archivo que no cabe ni con toda la memoria libre no se aplaza sin fin: el análisis se da por fallido a la primera, sin
    /// leerlo, y se avisa a la persona para que lo revise.
    /// </summary>
    [Theory]
    [InlineData(TipoAnalisisDocumento.VerificacionIa)]
    [InlineData(TipoAnalisisDocumento.DeteccionTrabajadores)]
    public async Task Un_archivo_que_no_cabe_nunca_en_memoria_acaba_en_una_persona(TipoAnalisisDocumento tipo)
    {
        _mundo.Trabajador();
        var almacen = new FileStorageServiceFalso();
        var archivo = await almacen.GuardarAsync(new MemoryStream(new byte[LimitesArchivoSubido.TamanoMaximoBytes * 2]), "grande.pdf");
        var presupuesto = new PresupuestoMemoriaDocumentos(Options.Create(new OpcionesPresupuestoMemoriaDocumentos
        { MaximoBytes = OpcionesPresupuestoMemoriaDocumentos.MinimoBytes }), TimeProvider.System);
        var esVerificacion = tipo == TipoAnalisisDocumento.VerificacionIa;
        var documento = esVerificacion
            ? DeTrabajador(Tipo(AmbitoAplicacion.Trabajador).Id, archivo)
            : DeEmpresa(Tipo(AmbitoAplicacion.Empresa).Id, archivo);
        var trabajo = new TrabajoAnalisisDocumento(documento.Id, null, tipo, documento.Version);
        Func<Task> analizar = esVerificacion
            ? () => new VerificacionIaDocumentoService(
                _mundo.DocumentosContexto, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto, Prohibido<IEmpresasQueryContext>(),
                almacen, Prohibido<IExtraccionMetadatosDocumentoIaService>(), Prohibido<IRevisionIaDocumentoRepository>(),
                new Instruccion(true), new TenantFijo(_tenantId), Prohibido<ITransaccionDocumentoBloqueado>(),
                Prohibido<IUnitOfWork>(), presupuesto).ProcesarDocumentoAsync(EncargoVerificacionIa.De(trabajo))
            : () => Deteccion(almacen, Prohibido<IExtraccionTrabajadoresIaService>(), presupuesto).ProcesarDocumentoAsync(documento.Id);

        var fallo = (await analizar.Should().ThrowAsync<Exception>()).Which;
        using var seguimiento = new SeguimientoReintentosAnalisisIa(new AlertaOperativaFalsa());
        seguimiento.RegistrarFallo(trabajo, fallo);

        fallo.Should().NotBeAssignableTo<PresupuestoMemoriaAgotadoException>("esa la aplaza quien procesa la cola");
        trabajo.Estado.Should().Be(EstadoTrabajoAnalisisDocumento.Fallido);
        _llamadasProhibidas.Should().BeEmpty();
        presupuesto.Reservado.Should().Be(0);
    }

    private DeteccionTrabajadoresService Deteccion(
        IFileStorageService almacen, IExtraccionTrabajadoresIaService extraccion, IPresupuestoMemoriaDocumentos presupuesto) =>
        new(_mundo.DocumentosContexto, _empresas, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto,
            almacen, extraccion, Prohibido<IDeteccionTrabajadorRepository>(), Prohibido<INotificacionUsuarioRepository>(),
            new Instruccion(true), new TenantFijo(_tenantId), Prohibido<IUnitOfWork>(), presupuesto);

    private static PresupuestoMemoriaDocumentos Presupuesto() =>
        new(Options.Create(new OpcionesPresupuestoMemoriaDocumentos()), TimeProvider.System);

    /// <summary>El proceso que leía el PDF puede seguir con él: se cuenta como un intento, pero su memoria no se devuelve aún.</summary>
    [Theory]
    [InlineData(TipoAnalisisDocumento.VerificacionIa)]
    [InlineData(TipoAnalisisDocumento.DeteccionTrabajadores)]
    public async Task Si_no_consta_que_terminara_la_lectura_su_reserva_espera_a_que_conste(TipoAnalisisDocumento analisis)
    {
        var almacen = new FileStorageServiceFalso();
        var presupuesto = Presupuesto();
        var terminacion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retenida = new EntradaPdfRetenidaException(terminacion.Task);
        var archivo = await almacen.GuardarAsync(new MemoryStream([1, 2, 3]), "a.pdf");
        Func<Task> analizar;
        if (analisis == TipoAnalisisDocumento.VerificacionIa)
        {
            var documento = DeTrabajador(Tipo(AmbitoAplicacion.Trabajador).Id, archivo);
            var servicio = new VerificacionIaDocumentoService(
                _mundo.DocumentosContexto, _mundo.TiposDocumentoContexto, _mundo.TrabajadoresContexto, Prohibido<IEmpresasQueryContext>(),
                almacen, new LecturaFallida("sin uso", retenida), Prohibido<IRevisionIaDocumentoRepository>(),
                new Instruccion(true), new TenantFijo(_tenantId), Prohibido<ITransaccionDocumentoBloqueado>(), Prohibido<IUnitOfWork>(), presupuesto);
            analizar = () => servicio.ProcesarDocumentoAsync(new EncargoVerificacionIa(documento.Id, DateTime.UtcNow, documento.Version));
        }
        else
        {
            var documento = DeEmpresa(Tipo(AmbitoAplicacion.Empresa).Id, archivo);
            var servicio = Deteccion(almacen, new ExtraccionFija { Excepcion = retenida }, presupuesto);
            analizar = () => servicio.ProcesarDocumentoAsync(documento.Id);
        }

        await analizar.Should().ThrowExactlyAsync<EntradaPdfRetenidaException>();

        presupuesto.Reservado.Should().BePositive();
        // El presupuesto entero solo cabe al devolverse el último byte. Esperar en la cola
        // deja libre el hilo para que se ejecute la continuación que devuelve la reserva.
        var siguiente = presupuesto.ReservarAsync(presupuesto.Maximo).AsTask();
        presupuesto.EnEspera.Should().Be(1);

        terminacion.SetResult(true);
        (await siguiente).Dispose();
        presupuesto.Reservado.Should().Be(0);
    }

    private sealed class LecturaFallida(string codigo, Exception? excepcion = null) : IExtraccionMetadatosDocumentoIaService
    {
        public Task<Result<MetadatosDocumentoExtraidosDto>> ExtraerAsync(
            byte[] contenidoPdf, string nombreTipoDocumento, Guid? documentoId = null, CancellationToken cancellationToken = default) =>
            excepcion is not null
                ? Task.FromException<Result<MetadatosDocumentoExtraidosDto>>(excepcion)
                : Task.FromResult(Result.Fallo<MetadatosDocumentoExtraidosDto>(Error.Crear(codigo, "fallo de prueba")));
    }

    private void VincularCliente(TipoDocumento tipo, bool lecturaActiva)
    {
        var cliente = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B12345674", false, null, null);
        _empresas.ListaEmpresas.Add(cliente);
        _empresas.ListaRelacionesEmpresariales.Add(RelacionEmpresarial.Crear(_mundo.EmpresaId, cliente.Id, DateTime.UtcNow));
        _mundo.TiposDocumentoContexto.ListaConfiguracionesIaDocumentoCliente.Add(
            new ConfiguracionIaDocumentoCliente(cliente.Id, tipo.Id, lecturaActiva));
    }

    private sealed class ExtraccionFija(params TrabajadorExtraidoDto[] listado) : IExtraccionTrabajadoresIaService
    {
        public int Llamadas { get; private set; }
        public Guid? DocumentoLeido { get; private set; }
        public Error? Fallo { get; init; }
        public Exception? Excepcion { get; init; }

        public Task<Result<IReadOnlyList<TrabajadorExtraidoDto>>> ExtraerAsync(
            byte[] contenidoPdf, CancellationToken cancellationToken = default, Guid? documentoId = null)
        {
            Llamadas++;
            DocumentoLeido = documentoId;
            if (Excepcion is not null)
                throw Excepcion;
            return Task.FromResult(Fallo is { } fallo
                ? Result.Fallo<IReadOnlyList<TrabajadorExtraidoDto>>(fallo)
                : Result.Exito<IReadOnlyList<TrabajadorExtraidoDto>>(listado));
        }
    }

    private sealed class Instruccion(bool habilitada) : IInstruccionTratamientoIaService
    {
        public Task<bool> EstaHabilitadaAsync(Guid tenantId, CancellationToken cancellationToken = default) => Task.FromResult(habilitada);
    }

    private sealed class TenantFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }
}
