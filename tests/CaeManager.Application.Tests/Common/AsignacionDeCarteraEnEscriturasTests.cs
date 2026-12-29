using CaeManager.Application.Centros.Commands.EliminarDocumentacionRequeridaCentro;
using CaeManager.Application.Centros.Commands.EstablecerDocumentacionRequeridaCentro;
using CaeManager.Application.Centros.Commands.RestaurarCentro;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Commands.RestaurarDocumento;
using CaeManager.Application.Documentos.Eventos;
using CaeManager.Application.Empresas.Commands.CrearEmpresa;
using CaeManager.Application.RelacionesEmpresariales;
using CaeManager.Application.Subcontratas.Commands.CrearSubcontrata;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Documentos;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Application.Tests.Proyectos;
using CaeManager.Application.Tests.TiposDocumento;
using CaeManager.Application.Tests.Vehiculos;
using CaeManager.Application.TiposDocumento.Commands.CrearTipoDocumento;
using CaeManager.Application.TiposDocumento.Commands.EditarTipoDocumento;
using CaeManager.Application.Vehiculos.Commands.CrearVehiculo;
using CaeManager.Domain.Common;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.RelacionesEmpresariales;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using Xunit;
using EmpresaRepositorioFalso = CaeManager.Application.Tests.Clientes.EmpresaRepositorioFalso;

namespace CaeManager.Application.Tests.Common;

/// <summary>
/// Asignación de Cartera en las escrituras que no la consultaban (hueco 8 del piloto Outbound):
/// restaurar un Documento, dar de alta un Vehículo, la Documentación requerida de un Centro y las
/// vinculaciones de una Empresa o Subcontrata nueva a sus Clientes empresariales y Empresas.
///
/// Un Gestor CAE de un Operador CAE externo solo escribe sobre lo que alcanza su cartera; fuera
/// de ella la fila «no existe» (mismo código que un Id inexistente, para no confirmar que existe).
/// Quien tiene acceso total —Administrador, incluido el Operador CAE externo con encargo de
/// administración, y Dirección CAE— no recibe recorte: <see cref="IAlcanceDatosService"/> le
/// devuelve null. Cartera ≠ aislamiento de Tenant: aquí no interviene RLS.
///
/// La garantía de que ningún comando nuevo olvide la comprobación es
/// <c>EscriturasSobreEntidadesConCarteraTests</c> (Architecture.Tests); esto prueba que la
/// comprobación está antes de escribir y que deja pasar lo que está dentro.
/// </summary>
public class AsignacionDeCarteraEnEscriturasTests
{
    private static readonly DateOnly Hoy = new(2026, 10, 16);

    /// <summary>Un Gestor CAE sin cartera vigente sobre este Tenant: todas las listas vacías.</summary>
    private static AlcanceDatosServiceFalso SinCartera() => new(tieneAccesoTotal: false);

    /// <summary>Administrador o Dirección CAE: sin restricción de cartera.</summary>
    private static AlcanceDatosServiceFalso AccesoTotal() => new();

    // ---- RestaurarDocumento

    [Fact]
    public async Task Restaurar_un_documento_fuera_de_la_cartera_responde_como_inexistente_y_no_lo_restaura()
    {
        var (handler, documento, unitOfWork) = RestaurarDocumento(SinCartera());

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documento.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
        documento.EstaEliminado.Should().BeTrue();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Restaurar_un_documento_dentro_de_la_cartera_lo_restaura()
    {
        var empresaId = Guid.NewGuid();
        var (handler, documento, _) = RestaurarDocumento(
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresaId]), empresaId);

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documento.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        documento.EstaEliminado.Should().BeFalse();
    }

    /// <summary>
    /// Documento de un Proyecto ya eliminado: el Cliente empresarial del Proyecto se resuelve sin el
    /// filtro de borrado lógico. Con la cartera de OTRO Cliente empresarial, «no existe» y sigue eliminado;
    /// con la del suyo, se restaura (que la resolución no deje pasar ni bloquee de más).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restaurar_un_documento_de_un_proyecto_eliminado_respeta_la_cartera_de_su_cliente_empresarial(bool carteraDelCliente)
    {
        var clienteEmpresarial = Guid.NewGuid();
        var proyecto = CaeManager.Domain.Proyectos.Proyecto.Crear(clienteEmpresarial, Guid.NewGuid(), "Obra de la nave", Hoy, null, null);
        proyecto.MarcarComoEliminado(Guid.NewGuid());
        var proyectos = new ProyectosQueryContextFalso();
        proyectos.ListaProyectos.Add(proyecto);

        var documento = Documento.DeProyecto(proyecto.Id, Guid.NewGuid(), Hoy, VigenciaDocumento.VenceEl(Hoy.AddYears(1)));
        documento.MarcarComoEliminado(Guid.NewGuid());
        var documentos = new CaeManager.Application.Tests.Documentos.DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var unitOfWork = new UnitOfWorkFalso();
        var alcance = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [carteraDelCliente ? clienteEmpresarial : Guid.NewGuid()]);
        var publicador = new PublisherFalso();
        var handler = new RestaurarDocumentoCommandHandler(
            documentos, new TenantActualFijo(documento.TenantId), alcance, proyectos, unitOfWork,
            new AltaAcreditacionesPlataformaServiceFalso(), new SerializacionAltasAcreditacionEmpresaFalsa(), new InvalidadorAlcanceInerte(), publicador,
            new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documento.Id), CancellationToken.None);

        if (carteraDelCliente)
        {
            resultado.EsExitoso.Should().BeTrue();
            documento.EstaEliminado.Should().BeFalse();
            publicador.Publicados.Should().Equal(new DocumentacionCambiadaEvent(documento.Id));
        }
        else
        {
            resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
            documento.EstaEliminado.Should().BeTrue();
            unitOfWork.VecesGuardado.Should().Be(0);
            publicador.Publicados.Should().BeEmpty();
        }
    }

    private static (RestaurarDocumentoCommandHandler, Documento, UnitOfWorkFalso) RestaurarDocumento(
        IAlcanceDatosService alcance, Guid? empresaId = null, PublisherFalso? publicador = null)
    {
        var documento = Documento.DeEmpresa(empresaId ?? Guid.NewGuid(), Guid.NewGuid(), Hoy, VigenciaDocumento.VenceEl(Hoy.AddYears(1)));
        documento.MarcarComoEliminado(Guid.NewGuid());
        var documentos = new CaeManager.Application.Tests.Documentos.DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var unitOfWork = new UnitOfWorkFalso();
        // El Documento recién construido no tiene Tenant sellado (Guid.Empty): el Tenant actual del
        // test es ese mismo, para que solo decida la cartera.
        var handler = new RestaurarDocumentoCommandHandler(
            documentos, new TenantActualFijo(documento.TenantId), alcance, new ProyectosQueryContextFalso(), unitOfWork,
            new AltaAcreditacionesPlataformaServiceFalso(), new SerializacionAltasAcreditacionEmpresaFalsa(), new InvalidadorAlcanceInerte(), publicador ?? new PublisherFalso(),
            new TransaccionDeComandoFalsa());
        return (handler, documento, unitOfWork);
    }

    /// <summary>El Documento restaurado puede completar el expediente de una Visita, igual que uno nuevo.</summary>
    [Fact]
    public async Task Restaurar_un_documento_de_empresa_publica_que_cambio_la_documentacion()
    {
        UnitOfWorkFalso? unitOfWork = null;
        var guardadosAlPublicar = -1;
        var publicador = new PublisherFalso { AlPublicar = () => guardadosAlPublicar = unitOfWork!.VecesGuardado };
        (var handler, var documento, unitOfWork) = RestaurarDocumento(AccesoTotal(), publicador: publicador);

        (await handler.Handle(new RestaurarDocumentoCommand(documento.Id), CancellationToken.None)).EsExitoso.Should().BeTrue();

        publicador.Publicados.Should().Equal(new DocumentacionCambiadaEvent(documento.Id));
        guardadosAlPublicar.Should().Be(1, "quien recibe el aviso lee el Documento ya restaurado");
    }

    [Fact]
    public async Task Restaurar_un_documento_de_Trabajador_revalida_la_cartera_dentro_de_la_transaccion()
    {
        var documento = Documento.DeTrabajador(Guid.NewGuid(), Guid.NewGuid(), Hoy, VigenciaDocumento.NoCaduca);
        documento.MarcarComoEliminado(Guid.NewGuid());
        var documentos = new CaeManager.Application.Tests.Documentos.DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var acceso = new AlcanceMemoizadoFalso(AccesoTotal());
        var publicador = new PublisherFalso();
        var unidad = new UnitOfWorkFalso();
        var handler = new RestaurarDocumentoCommandHandler(
            documentos, new TenantActualFijo(documento.TenantId), acceso, new ProyectosQueryContextFalso(), unidad,
            new AltaAcreditacionesPlataformaServiceFalso(), new SerializacionAltasAcreditacionEmpresaFalsa(),
            acceso, publicador, new TransaccionConRevocacion(acceso));

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documento.Id), CancellationToken.None);

        acceso.Invalidaciones.Should().BeGreaterThan(0);
        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
        documento.EstaEliminado.Should().BeTrue();
        unidad.VecesGuardado.Should().Be(0);
        publicador.Publicados.Should().BeEmpty();
    }

    private sealed class TransaccionConRevocacion(AlcanceMemoizadoFalso acceso) : ITransaccionDeComando
    {
        public Task<Result> EjecutarAsync(
            Func<CancellationToken, Task<Result>> operacion, CancellationToken cancellationToken = default)
        {
            // En este doble, null permite ver a todos los Trabajadores incluso sin acceso total.
            acceso.Sustituir(new AlcanceDatosServiceFalso(tieneAccesoTotal: false, trabajadorIdsVisibles: []));
            return operacion(cancellationToken);
        }
    }

    // ---- Cartera revocada mientras se espera el candado de la regla A-1 (revisión Codex de la PR #2104, ronda 2)

    [Fact]
    public async Task Restaurar_un_documento_de_empresa_cuya_cartera_se_revoca_mientras_espera_el_candado_no_lo_restaura()
    {
        var documento = Documento.DeEmpresa(Guid.NewGuid(), Guid.NewGuid(), Hoy, VigenciaDocumento.VenceEl(Hoy.AddYears(1)));
        documento.MarcarComoEliminado(Guid.NewGuid());
        var documentos = new CaeManager.Application.Tests.Documentos.DocumentoRepositorioFalso();
        documentos.Documentos.Add(documento);
        var unitOfWork = new UnitOfWorkFalso();
        var altas = new AltaAcreditacionesPlataformaServiceFalso();
        var alcance = new AlcanceMemoizadoFalso(AccesoTotal());
        var serializacion = new SerializacionAltasAcreditacionEmpresaFalsa { AlTomarElCandado = () => alcance.Revocar() };
        var handler = new RestaurarDocumentoCommandHandler(
            documentos, new TenantActualFijo(documento.TenantId), alcance, new ProyectosQueryContextFalso(), unitOfWork,
            altas, serializacion, alcance, new PublisherFalso(),
            new TransaccionDeComandoFalsa());

        var resultado = await handler.Handle(new RestaurarDocumentoCommand(documento.Id), CancellationToken.None);

        serializacion.Llamadas.Should().Be(1, "la primera comprobación, con la cartera aún vigente, deja pasar hasta el candado");
        resultado.Error.Codigo.Should().Be("Documento.NoEncontrado");
        documento.EstaEliminado.Should().BeTrue();
        unitOfWork.VecesGuardado.Should().Be(0);
        altas.Recibidas.Should().BeEmpty();
    }

    [Fact]
    public async Task Quitar_la_documentacion_requerida_de_un_centro_cuya_cartera_se_revoca_mientras_espera_el_candado_no_borra_la_fila()
    {
        var (centro, tipo, _, _, filas) = MundoCentro();
        filas.Agregar(new TipoDocumentoCentro(tipo.Id, centro.Id, true, null, false, null, null, null));
        var unitOfWork = new UnitOfWorkFalso();
        var altas = new AltaAcreditacionesPlataformaServiceFalso();
        var alcance = new AlcanceMemoizadoFalso(AccesoTotal());
        var serializacion = new SerializacionAltasAcreditacionEmpresaFalsa { AlTomarElCandado = () => alcance.Revocar() };
        var handler = new EliminarDocumentacionRequeridaCentroCommandHandler(filas, alcance, unitOfWork, altas, serializacion, alcance);

        var resultado = await handler.Handle(
            new EliminarDocumentacionRequeridaCentroCommand(centro.Id, tipo.Id), CancellationToken.None);

        serializacion.Llamadas.Should().Be(1);
        resultado.Error.Codigo.Should().Be("DocumentacionRequeridaCentro.CentroNoEncontrado");
        filas.Relaciones.Should().ContainSingle();
        unitOfWork.VecesGuardado.Should().Be(0);
        altas.Recibidas.Should().BeEmpty();
    }

    [Fact]
    public async Task Restaurar_un_centro_cuya_cartera_se_revoca_mientras_espera_el_candado_no_lo_restaura()
    {
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta Norte", direccion: "Calle Ficticia 1, 28000 Ciudad");
        centro.MarcarComoEliminado(Guid.NewGuid());
        var centros = new CaeManager.Application.Tests.Centros.CentroRepositorioFalso();
        centros.Centros.Add(centro);
        var consultas = new CentrosQueryContextFalso();
        consultas.ListaCanalesGestionDocumental.Add(CanalGestionDocumental.DePlataforma(centro.Id, "Plataforma", Guid.NewGuid(), null, null, null));
        var unitOfWork = new UnitOfWorkFalso();
        var altas = new AltaAcreditacionesPlataformaServiceFalso();
        var alcance = new AlcanceMemoizadoFalso(AccesoTotal());
        // La autorización de escritura del pipeline memoiza el alcance antes de que el handler espere el candado.
        await alcance.TieneAccesoTotalAsync();
        var serializacion = new SerializacionAltasAcreditacionEmpresaFalsa { AlTomarElCandado = () => alcance.Revocar() };
        var handler = new CaeManager.Application.Centros.Commands.RestaurarCentro.RestaurarCentroCommandHandler(
            consultas, new TenantActualFijo(centro.TenantId), alcance, unitOfWork, altas, serializacion, centros, alcance,
            new EmpresasQueryContextFalso(), CaeManager.Application.Tests.Empresas.LimitesDePrueba.SinEmpresaPropia());

        var resultado = await handler.Handle(
            new CaeManager.Application.Centros.Commands.RestaurarCentro.RestaurarCentroCommand(centro.Id), CancellationToken.None);

        serializacion.Llamadas.Should().Be(1);
        resultado.Error.Codigo.Should().Be("Centro.NoEncontrado");
        centro.EstaEliminado.Should().BeTrue();
        unitOfWork.VecesGuardado.Should().Be(0);
        altas.Recibidas.Should().BeEmpty();
    }

    // ---- RestaurarCentro

    [Fact]
    public async Task Restaurar_un_centro_desde_el_portal_del_cliente_empresarial_titular_responde_como_inexistente()
    {
        var empresaTitularId = Guid.NewGuid();
        var alcancePortal = new AlcanceDatosServiceFalso(
            tieneAccesoTotal: false, clienteIdsVisibles: [empresaTitularId], ladoDeGestion: false);
        var (handler, centro, unitOfWork) = CrearRestauradorDeCentro(empresaTitularId, alcancePortal);
        (await alcancePortal.ClienteVisibleAsync(empresaTitularId)).Should().BeTrue();

        var inexistente = await handler.Handle(new RestaurarCentroCommand(Guid.NewGuid()), default);
        var denegado = await handler.Handle(new RestaurarCentroCommand(centro.Id), default);

        denegado.EsFallido.Should().BeTrue();
        inexistente.Error.Codigo.Should().Be("Centro.NoEncontrado");
        denegado.Error.Codigo.Should().Be(inexistente.Error.Codigo);
        denegado.Error.Mensaje.Should().Be(inexistente.Error.Mensaje);
        centro.EstaEliminado.Should().BeTrue();
        unitOfWork.VecesGuardado.Should().Be(0);
    }

    [Fact]
    public async Task Restaurar_un_centro_en_comunicaciones_solo_inbound_responde_como_inexistente_con_el_tenant_entero()
    {
        IAlcanceDatosService alcance = AccesoTotal();
        var (handler, centro, unitOfWork) = CrearRestauradorDeCentro(Guid.NewGuid(), alcance);

        using (AmbitoComunicacionesSoloInbound.Fijar(acotada: true))
        {
            (await alcance.AlcanzaElTenantEnteroAsync()).Should().BeTrue();
            var inexistente = await handler.Handle(new RestaurarCentroCommand(Guid.NewGuid()), default);
            var denegado = await handler.Handle(new RestaurarCentroCommand(centro.Id), default);

            denegado.EsFallido.Should().BeTrue();
            inexistente.Error.Codigo.Should().Be("Centro.NoEncontrado");
            denegado.Error.Codigo.Should().Be(inexistente.Error.Codigo);
            denegado.Error.Mensaje.Should().Be(inexistente.Error.Mensaje);
            centro.EstaEliminado.Should().BeTrue();
            unitOfWork.VecesGuardado.Should().Be(0);
        }

        var permitido = await handler.Handle(new RestaurarCentroCommand(centro.Id), default);

        permitido.EsExitoso.Should().BeTrue();
        centro.EstaEliminado.Should().BeFalse();
        unitOfWork.VecesGuardado.Should().Be(1);
    }

    private static (RestaurarCentroCommandHandler, Centro, UnitOfWorkFalso) CrearRestauradorDeCentro(
        Guid empresaTitularId, IAlcanceDatosService alcance)
    {
        var centro = new Centro(empresaTitularId, Guid.NewGuid(), "Planta Norte");
        centro.MarcarComoEliminado(Guid.NewGuid());
        var centros = new CaeManager.Application.Tests.Centros.CentroRepositorioFalso();
        centros.Centros.Add(centro);
        var unitOfWork = new UnitOfWorkFalso();
        var handler = new RestaurarCentroCommandHandler(
            new CentrosQueryContextFalso(), new TenantActualFijo(centro.TenantId), alcance, unitOfWork,
            new AltaAcreditacionesPlataformaServiceFalso(), new SerializacionAltasAcreditacionEmpresaFalsa(),
            centros, new InvalidadorAlcanceInerte(), new EmpresasQueryContextFalso(),
            CaeManager.Application.Tests.Empresas.LimitesDePrueba.SinEmpresaPropia());
        return (handler, centro, unitOfWork);
    }

    // ---- CrearVehiculo

    [Fact]
    public async Task Crear_un_vehiculo_de_una_empresa_fuera_de_la_cartera_responde_como_inexistente()
    {
        var (handler, empresa, vehiculos) = CrearVehiculo(SinCartera());

        var resultado = await handler.Handle(
            new CrearVehiculoCommand(empresa.Id, null, "Furgoneta", "Transit", "1234ABC"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Vehiculo.EmpresaNoEncontrada");
        vehiculos.Vehiculos.Should().BeEmpty();
    }

    [Fact]
    public async Task Crear_un_vehiculo_de_una_subcontrata_fuera_de_la_cartera_responde_como_inexistente()
    {
        var (handler, subcontrata, vehiculos) = CrearVehiculo(SinCartera());

        var resultado = await handler.Handle(
            new CrearVehiculoCommand(null, subcontrata.Id, "Furgoneta", "Transit", "1234ABC"), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Vehiculo.SubcontrataNoEncontrada");
        vehiculos.Vehiculos.Should().BeEmpty();
    }

    [Fact]
    public async Task Crear_un_vehiculo_de_una_empresa_dentro_de_la_cartera_lo_da_de_alta()
    {
        var empresa = new Empresa("Montajes Getafe S.L.", null);
        var (handler, _, vehiculos) = CrearVehiculo(
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, empresaIdsVisibles: [empresa.Id]), empresa);

        var resultado = await handler.Handle(
            new CrearVehiculoCommand(empresa.Id, null, "Furgoneta", "Transit", "1234ABC"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        vehiculos.Vehiculos.Should().ContainSingle();
    }

    [Fact]
    public async Task Con_acceso_total_crear_un_vehiculo_no_tiene_recorte_de_cartera()
    {
        var (handler, empresa, vehiculos) = CrearVehiculo(AccesoTotal());

        var resultado = await handler.Handle(
            new CrearVehiculoCommand(empresa.Id, null, "Furgoneta", "Transit", "1234ABC"), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        vehiculos.Vehiculos.Should().ContainSingle();
    }

    private static (CrearVehiculoCommandHandler, Empresa, VehiculoRepositorioFalso) CrearVehiculo(
        IAlcanceDatosService alcance, Empresa? empresa = null)
    {
        empresa ??= new Empresa("Montajes Getafe S.L.", null);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var vehiculos = new VehiculoRepositorioFalso();
        return (new CrearVehiculoCommandHandler(vehiculos, empresas, alcance, new UnitOfWorkFalso(),
            CaeManager.Application.Tests.Empresas.LimitesDePrueba.SinEmpresaPropia(), new InvalidadorAlcanceInerte()), empresa, vehiculos);
    }

    // ---- Documentación requerida de un Centro

    [Fact]
    public async Task Establecer_la_documentacion_requerida_de_un_centro_fuera_de_la_cartera_responde_como_inexistente()
    {
        var (centro, tipo, centros, tipos, filas) = MundoCentro();
        var handler = new EstablecerDocumentacionRequeridaCentroCommandHandler(
            filas, centros, tipos, new AltaAcreditacionesPlataformaServiceFalso(), SinCartera(), new UnitOfWorkFalso(), new VerificadorArchivoAlmacenadoPermisivo(), new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa());

        var resultado = await handler.Handle(
            new EstablecerDocumentacionRequeridaCentroCommand(centro.Id, tipo.Id, true, null, false, null, null, null),
            CancellationToken.None);

        resultado.Error.Codigo.Should().Be("DocumentacionRequeridaCentro.CentroNoEncontrado");
        filas.Relaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Establecer_la_documentacion_requerida_de_un_centro_dentro_de_la_cartera_la_guarda()
    {
        var (centro, tipo, centros, tipos, filas) = MundoCentro();
        var handler = new EstablecerDocumentacionRequeridaCentroCommandHandler(
            filas, centros, tipos, new AltaAcreditacionesPlataformaServiceFalso(),
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centro.Id]), new UnitOfWorkFalso(), new VerificadorArchivoAlmacenadoPermisivo(), new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa());

        var resultado = await handler.Handle(
            new EstablecerDocumentacionRequeridaCentroCommand(centro.Id, tipo.Id, true, null, false, null, null, null),
            CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        filas.Relaciones.Should().ContainSingle();
    }

    [Fact]
    public async Task Quitar_la_documentacion_requerida_de_un_centro_fuera_de_la_cartera_no_borra_la_fila()
    {
        var (centro, tipo, _, _, filas) = MundoCentro();
        filas.Agregar(new TipoDocumentoCentro(tipo.Id, centro.Id, true, null, false, null, null, null));
        var handler = new EliminarDocumentacionRequeridaCentroCommandHandler(
            filas, SinCartera(), new UnitOfWorkFalso(), new AltaAcreditacionesPlataformaServiceFalso(), new SerializacionAltasAcreditacionEmpresaFalsa(), new InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(
            new EliminarDocumentacionRequeridaCentroCommand(centro.Id, tipo.Id), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("DocumentacionRequeridaCentro.CentroNoEncontrado");
        filas.Relaciones.Should().ContainSingle();
    }

    [Fact]
    public async Task Quitar_la_documentacion_requerida_de_un_centro_dentro_de_la_cartera_borra_la_fila()
    {
        var (centro, tipo, _, _, filas) = MundoCentro();
        filas.Agregar(new TipoDocumentoCentro(tipo.Id, centro.Id, true, null, false, null, null, null));
        var handler = new EliminarDocumentacionRequeridaCentroCommandHandler(
            filas, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centro.Id]), new UnitOfWorkFalso(),
            new AltaAcreditacionesPlataformaServiceFalso(), new SerializacionAltasAcreditacionEmpresaFalsa(), new InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(
            new EliminarDocumentacionRequeridaCentroCommand(centro.Id, tipo.Id), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        filas.Relaciones.Should().BeEmpty();
    }

    private static (Centro, TipoDocumento, CentrosQueryContextFalso, TiposDocumentoQueryContextFalso, TipoDocumentoCentroRepositorioFalso)
        MundoCentro()
    {
        var centro = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta de Getafe");
        var centros = new CentrosQueryContextFalso();
        centros.ListaCentros.Add(centro);
        var tipo = new TipoDocumento(
            "Reconocimiento médico", vigenciaMeses: null, aplicaVencimientoAutomatico: false, orden: 1,
            AmbitoAplicacion.Trabajador, RequisitoDocumental.Si);
        var tipos = new TiposDocumentoQueryContextFalso();
        tipos.ListaTiposDocumento.Add(tipo);
        return (centro, tipo, centros, tipos, new TipoDocumentoCentroRepositorioFalso());
    }

    // ---- Centros de un Tipo de documento (misma Documentación requerida del Centro, por el otro lado)

    [Fact]
    public async Task Crear_un_tipo_de_documento_requerido_en_un_centro_fuera_de_la_cartera_responde_como_inexistente()
    {
        var (centro, _, centros, _, filas) = MundoCentro();
        var repositorio = new TipoDocumentoRepositorioFalso();
        var handler = new CrearTipoDocumentoCommandHandler(repositorio, filas, centros, SinCartera(), new UnitOfWorkFalso(), new CurrentUserServiceFalso(rol: "Administrador"), new CaeManager.Application.Common.InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(ComandoCrearTipo([centro.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("TipoDocumento.CentroNoEncontrado");
        filas.Relaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Crear_un_tipo_de_documento_requerido_en_un_centro_dentro_de_la_cartera_lo_vincula()
    {
        var (centro, _, centros, _, filas) = MundoCentro();
        var handler = new CrearTipoDocumentoCommandHandler(
            new TipoDocumentoRepositorioFalso(), filas, centros,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centro.Id]), new UnitOfWorkFalso(), new CurrentUserServiceFalso(rol: "Administrador"), new CaeManager.Application.Common.InvalidadorAlcanceInerte());

        var resultado = await handler.Handle(ComandoCrearTipo([centro.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        filas.Relaciones.Should().ContainSingle(f => f.CentroId == centro.Id);
    }

    [Fact]
    public async Task Editar_un_tipo_de_documento_no_vincula_un_centro_nuevo_fuera_de_la_cartera()
    {
        var (centro, tipo, centros, _, filas) = MundoCentro();
        var handler = EditarTipo(tipo, centros, filas, SinCartera());

        var resultado = await handler.Handle(ComandoEditarTipo(tipo, [centro.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("TipoDocumento.CentroNoEncontrado");
        filas.Relaciones.Should().BeEmpty();
    }

    [Fact]
    public async Task Editar_un_tipo_de_documento_no_quita_por_ausencia_un_centro_fuera_de_la_cartera()
    {
        // § 6: el Gestor CAE no veía el Centro ajeno en el selector, así que no pudo desmarcarlo;
        // solo se quita el Centro de su cartera que sí dejó de marcar.
        var (centroAjeno, tipo, centros, _, filas) = MundoCentro();
        var centroPropio = new Centro(Guid.NewGuid(), Guid.NewGuid(), "Planta de Coslada");
        centros.ListaCentros.Add(centroPropio);
        filas.Agregar(new TipoDocumentoCentro(tipo.Id, centroAjeno.Id));
        filas.Agregar(new TipoDocumentoCentro(tipo.Id, centroPropio.Id));
        var handler = EditarTipo(
            tipo, centros, filas, new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [centroPropio.Id]));

        var resultado = await handler.Handle(ComandoEditarTipo(tipo, []) with
        {
            CentroIdsOriginales = [centroPropio.Id, centroAjeno.Id]
        }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        filas.Relaciones.Select(f => f.CentroId).Should().Equal(centroAjeno.Id);
    }

    [Fact]
    public async Task Editar_un_tipo_de_documento_con_acceso_total_quita_por_ausencia_cualquier_centro()
    {
        var (centro, tipo, centros, _, filas) = MundoCentro();
        filas.Agregar(new TipoDocumentoCentro(tipo.Id, centro.Id));
        var handler = EditarTipo(tipo, centros, filas, AccesoTotal());

        var resultado = await handler.Handle(ComandoEditarTipo(tipo, []) with { CentroIdsOriginales = [centro.Id] }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        filas.Relaciones.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Editar_un_tipo_de_documento_sin_tocar_los_centros_conserva_lo_que_cambio_desde_que_se_abrio(bool anadido)
    {
        var (centro, tipo, centros, _, filas) = MundoCentro();
        // Al abrir, el Centro estaba marcado solo si después se retiró desde sus requisitos.
        IReadOnlyList<Guid> alAbrir = anadido ? [] : [centro.Id];
        if (anadido)
            filas.Agregar(new TipoDocumentoCentro(tipo.Id, centro.Id));
        var handler = EditarTipo(tipo, centros, filas, AccesoTotal());

        var resultado = await handler.Handle(
            ComandoEditarTipo(tipo, alAbrir) with { CentroIdsOriginales = alAbrir }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        filas.Relaciones.Should().HaveCount(anadido ? 1 : 0);
    }

    [Theory]
    [InlineData(RequisitoDocumental.Si, TiposContratacion.CuentaAjena)]
    [InlineData(RequisitoDocumental.No, null)]
    public async Task Cambiar_cuando_se_pide_un_tipo_se_rechaza_si_otra_persona_desmarco_un_centro_que_se_conserva(
        RequisitoDocumental requerido, TiposContratacion? serie)
    {
        // Al abrir, el Centro estaba marcado. Otra persona lo desmarcó: allí ya solo se pide por defecto.
        var (centro, tipo, centros, _, filas) = MundoCentro();
        var unidad = new UnitOfWorkFalso();
        var handler = EditarTipo(tipo, centros, filas, AccesoTotal(), unidad);
        var comando = ComandoEditarTipo(tipo, [centro.Id]) with
        {
            CentroIdsOriginales = [centro.Id],
            Requerido = requerido,
            TiposContratacionDeSerie = serie
        };

        var resultado = await handler.Handle(comando, CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("TipoDocumento.CentrosCambiados");
        resultado.Error.Mensaje.Should().NotBeNullOrWhiteSpace();
        unidad.VecesGuardado.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cambiar_cuando_se_pide_un_tipo_se_guarda_si_el_centro_conservado_tiene_fila_propia(bool incluido)
    {
        // Con fila propia manda ella, también si otra persona la convirtió en exclusión: el valor por defecto no le afecta.
        var (centro, tipo, centros, _, filas) = MundoCentro();
        filas.Agregar(new TipoDocumentoCentro(tipo.Id, centro.Id, incluido));
        var handler = EditarTipo(tipo, centros, filas, AccesoTotal());

        var resultado = await handler.Handle(ComandoEditarTipo(tipo, [centro.Id]) with
        {
            CentroIdsOriginales = [centro.Id],
            TiposContratacionDeSerie = TiposContratacion.CuentaAjena
        }, CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        tipo.TiposContratacionDeSerie.Should().Be(TiposContratacion.CuentaAjena);
        filas.Relaciones.Should().ContainSingle().Which.Incluido.Should().Be(incluido);
    }

    private static CrearTipoDocumentoCommand ComandoCrearTipo(IReadOnlyList<Guid> centroIds) => new(
        "Formación en altura", null, false, 1, AmbitoAplicacion.Trabajador, RequisitoDocumental.Si,
        NaturalezaJuridica.RequisitoCliente, null, null, null, null, null, centroIds);

    private static EditarTipoDocumentoCommand ComandoEditarTipo(TipoDocumento tipo, IReadOnlyList<Guid> centroIds) => new(
        tipo.Id, tipo.Nombre, null, false, 1, RequisitoDocumental.Si, NaturalezaJuridica.RequisitoCliente,
        null, null, null, null, null, centroIds);

    private static EditarTipoDocumentoCommandHandler EditarTipo(
        TipoDocumento tipo, CentrosQueryContextFalso centros, TipoDocumentoCentroRepositorioFalso filas, IAlcanceDatosService alcance,
        UnitOfWorkFalso? unidad = null)
    {
        var repositorio = new TipoDocumentoRepositorioFalso();
        repositorio.Agregar(tipo);
        return new EditarTipoDocumentoCommandHandler(
            repositorio, filas, centros, new AltaAcreditacionesPlataformaServiceFalso(), alcance, unidad ?? new UnitOfWorkFalso(), new CaeManager.Application.Tests.Documentos.SerializacionAltasAcreditacionEmpresaFalsa(), new CurrentUserServiceFalso(rol: "Administrador"));
    }

    // ---- Vinculaciones de una Empresa o Subcontrata nueva

    [Fact]
    public async Task Crear_una_empresa_vinculada_a_un_cliente_fuera_de_la_cartera_responde_como_inexistente()
    {
        var cliente = Empresa.CrearComoCliente("Industrias del Henares S.A.", "B12345674", false, null, null);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(cliente);
        var repositorio = new EmpresaRepositorioFalso();
        var handler = new CrearEmpresaCommandHandler(
            repositorio, relacionEmpresarialRepositorio: null!, empresas, SinCartera(), new UnitOfWorkFalso(), CaeManager.Application.Tests.Empresas.LimitesDePrueba.SinEmpresaPropia());

        var resultado = await handler.Handle(
            new CrearEmpresaCommand("Montajes Getafe S.L.", null, [cliente.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Empresa.ClienteNoEncontrado");
        repositorio.Empresas.Should().BeEmpty();
    }

    [Fact]
    public async Task Crear_una_empresa_vinculada_a_un_cliente_dentro_de_la_cartera_la_da_de_alta_con_su_relacion()
    {
        var cliente = Empresa.CrearComoCliente("Industrias del Henares S.A.", "B12345674", false, null, null);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(cliente);
        var repositorio = new EmpresaRepositorioFalso();
        var relaciones = new RelacionesQueSoloAnotanAltas();
        var handler = new CrearEmpresaCommandHandler(
            repositorio, relaciones, empresas,
            new AlcanceDatosServiceFalso(tieneAccesoTotal: false, clienteIdsVisibles: [cliente.Id]), new UnitOfWorkFalso(), CaeManager.Application.Tests.Empresas.LimitesDePrueba.SinEmpresaPropia());

        var resultado = await handler.Handle(
            new CrearEmpresaCommand("Montajes Getafe S.L.", null, [cliente.Id]), CancellationToken.None);

        resultado.EsExitoso.Should().BeTrue();
        relaciones.Altas.Should().Equal((resultado.Valor, cliente.Id));
    }

    [Fact]
    public async Task Crear_una_subcontrata_vinculada_a_una_empresa_fuera_de_la_cartera_responde_como_inexistente()
    {
        var empresa = new Empresa("Montajes Getafe S.L.", null);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(empresa);
        var repositorio = new EmpresaRepositorioFalso();
        var handler = new CrearSubcontrataCommandHandler(
            repositorio, relacionEmpresarialRepositorio: null!, empresas, SinCartera(), new UnitOfWorkFalso());

        var resultado = await handler.Handle(
            new CrearSubcontrataCommand("Andamios del Sur S.L.", null, [], [empresa.Id]), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subcontrata.EmpresaNoEncontrada");
        repositorio.Empresas.Should().BeEmpty();
    }

    [Fact]
    public async Task Crear_una_subcontrata_vinculada_a_un_cliente_fuera_de_la_cartera_responde_como_inexistente()
    {
        var cliente = Empresa.CrearComoCliente("Industrias del Henares S.A.", "B12345674", false, null, null);
        var empresas = new EmpresasQueryContextFalso();
        empresas.ListaEmpresas.Add(cliente);
        var repositorio = new EmpresaRepositorioFalso();
        var handler = new CrearSubcontrataCommandHandler(
            repositorio, relacionEmpresarialRepositorio: null!, empresas, SinCartera(), new UnitOfWorkFalso());

        var resultado = await handler.Handle(
            new CrearSubcontrataCommand("Andamios del Sur S.L.", null, [cliente.Id], []), CancellationToken.None);

        resultado.Error.Codigo.Should().Be("Subcontrata.ClienteNoEncontrado");
        repositorio.Empresas.Should().BeEmpty();
    }

    private sealed class TenantActualFijo(Guid? tenantId) : ITenantActual
    {
        public Guid? TenantId => tenantId;
    }

    /// <summary>Solo anota las altas de arista; cualquier otra llamada es un uso inesperado en estos tests.</summary>
    private sealed class RelacionesQueSoloAnotanAltas : IRelacionEmpresarialRepository
    {
        public List<(Guid Proveedora, Guid Cliente)> Altas { get; } = [];

        public Task<bool> AgregarSiNoVigenteAsync(
            Guid proveedoraId, Guid clienteId, DateTime ahora, Guid? enmarcadaEnId = null, CancellationToken cancellationToken = default)
        {
            Altas.Add((proveedoraId, clienteId));
            return Task.FromResult(true);
        }

        public void Agregar(RelacionEmpresarial relacion) => throw new NotImplementedException();

        public Task<ContrapartesVigentes> ObtenerContrapartesVigentesAsync(Guid proveedoraId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> CerrarVigenteAsync(Guid proveedoraId, Guid clienteId, DateTime ahora, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<RelacionEmpresarial?> ObtenerVigentePorParAsync(Guid proveedoraId, Guid clienteId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<Guid?> ObtenerCandidatoUnicoParaEnmarcarAsync(
            IReadOnlyCollection<Guid> empresaIdsCandidatas, Guid clienteId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<bool> CreariaUnCicloAsync(Guid relacionId, Guid propuestaEnmarcadaEnId, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }
}
