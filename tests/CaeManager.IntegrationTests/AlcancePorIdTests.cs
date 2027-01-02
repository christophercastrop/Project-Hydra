using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Blindaje42.Commands.RegistrarRespuestaCertificacionTgss;
using CaeManager.Application.Blindaje42.Queries.ObtenerJustificanteCertificacionTgssParaDescarga;
using CaeManager.Application.Auditoria;
using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Documentos;
using CaeManager.Application.Empresas;
using CaeManager.Application.Gestiones;
using CaeManager.Application.Inbound.ConsentimientoLectura;
using CaeManager.Application.Operaciones;
using CaeManager.Application.Proyectos;
using CaeManager.Application.Subcontratas.Queries.ObtenerSubcontrataPorId;
using CaeManager.Application.Tenants;
using CaeManager.Application.TiposDocumento;
using CaeManager.Application.Trabajadores;
using CaeManager.Application.Vehiculos;
using CaeManager.Application.Visitas;
using CaeManager.Application.Visitas.Queries.ObtenerVisitaPorId;
using CaeManager.Domain.Common;
using CaeManager.Application.Documentos.DocumentacionBase;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentacionBaseTrabajadores;
using CaeManager.Application.Documentos.Queries.ObtenerDocumentoPorId;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Blindaje42;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Subcontratas;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Vehiculos;
using CaeManager.Domain.Visitas;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using FluentAssertions.Execution;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests;

/// <summary>
/// Verifica el fix del Issue #18 (IDOR): las consultas `*PorId*` deben
/// respetar el alcance por cartera de <see cref="IAlcanceDatosService"/> —
/// un Id fuera de la cartera del usuario actual debe comportarse
/// exactamente igual que una ficha inexistente, sin confirmar que la fila existe.
/// PostgreSQL ejecuta las consultas de detalle y la proyección paginada del historial.
/// </summary>
public class AlcancePorIdTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private CaeManagerDbContext _dbContext = null!;

    private Empresa _clienteVisible = null!;
    private Empresa _clienteAjeno = null!;
    private Documento _documentoDeTrabajadorVisible = null!;
    private Documento _documentoDeTrabajadorAjeno = null!;
    private Guid _trabajadorVisibleId;

    // Instante único del test: la siembra y las superficies que se miden leen el mismo día de negocio aunque la ejecución cruce
    // la medianoche de Europe/Madrid (RelojDePrueba, issue #2073). Se fija dentro del cuerpo de cada test, no solo en InitializeAsync.
    private readonly DateTimeOffset _instante = DateTimeOffset.UtcNow;

    public async Task InitializeAsync()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var tenantActual = new TenantActualAmbiental { TenantId = TenantSeedData.IdPorDefecto };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        _dbContext = new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
        await _dbContext.Database.MigrateAsync();

        _clienteVisible = Empresa.CrearComoCliente("Cadena Industrial Iberia S.A.", "B12345674", true, null, null);
        _clienteAjeno = Empresa.CrearComoCliente("Otro cliente, de otra cartera", "P1234567D", false, null, null);
        _dbContext.Empresas.AddRange(_clienteVisible, _clienteAjeno);

        var empresa = new Empresa("Ibertec S.A.");
        _dbContext.Empresas.Add(empresa);

        var centroVisible = new Centro(_clienteVisible.Id, empresa.Id, "Planta Sevilla");
        var centroAjeno = new Centro(_clienteAjeno.Id, empresa.Id, "Planta de otra cartera");
        _dbContext.Centros.AddRange(centroVisible, centroAjeno);

        var trabajadorVisible = Trabajador.DeEmpresa(empresa.Id, "Alvaro", "Sanchez Martin", "77189989B");
        var trabajadorAjeno = Trabajador.DeEmpresa(empresa.Id, "Otro", "Trabajador Ajeno", "12345678Z");
        _dbContext.Trabajadores.AddRange(trabajadorVisible, trabajadorAjeno);
        _trabajadorVisibleId = trabajadorVisible.Id;

        _dbContext.Asignaciones.AddRange(
            new Asignacion(trabajadorVisible.Id, centroVisible.Id, DiaDeNegocio.Hoy()),
            new Asignacion(trabajadorAjeno.Id, centroAjeno.Id, DiaDeNegocio.Hoy()));

        await _dbContext.SaveChangesAsync();

        // Documento de vigilancia de la salud — el caso más sensible del Issue #18:
        // un DNI/Id de Trabajador fuera de cartera no debe poder leerse por Id.
        // El tipo se elige por nombre, nunca «el primero que devuelva la base»: sin ORDER BY
        // PostgreSQL puede devolver «Certificado de aptitud médica», que comparte nombre
        // canónico de fichero e indicador de documentación base con los tipos médicos que
        // crean los tests de abajo, y este documento pasaría a contar como uno anterior
        // del mismo día (fallo intermitente en la cola de fusión, 2026-10-09).
        var tipoDocumentoTrabajador = await _dbContext.TiposDocumento
            .SingleAsync(t => t.AmbitoAplicacion == AmbitoAplicacion.Trabajador && t.Nombre == "Primeros auxilios");

        _documentoDeTrabajadorVisible = Documento.DeTrabajador(
            trabajadorVisible.Id, tipoDocumentoTrabajador.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca);
        _documentoDeTrabajadorAjeno = Documento.DeTrabajador(
            trabajadorAjeno.Id, tipoDocumentoTrabajador.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca);
        _dbContext.Documentos.AddRange(_documentoDeTrabajadorVisible, _documentoDeTrabajadorAjeno);

        await _dbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task Un_documento_de_Proyecto_borrado_logicamente_devuelve_null_sin_excepcion()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var centro = await _dbContext.Centros.FirstAsync(c => c.ClienteId == _clienteVisible.Id);
        var proyecto = CaeManager.Domain.Proyectos.Proyecto.Crear(
            _clienteVisible.Id, centro.Id, "Obra eliminada", DiaDeNegocio.Hoy(), null, null);
        _dbContext.Proyectos.Add(proyecto);
        var documento = Documento.DeProyecto(
            proyecto.Id, _documentoDeTrabajadorVisible.TipoDocumentoId, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca);
        _dbContext.Documentos.Add(documento);
        await _dbContext.SaveChangesAsync();
        proyecto.MarcarComoEliminado(Guid.NewGuid());
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        (await _dbContext.Proyectos.AnyAsync(p => p.Id == proyecto.Id)).Should().BeFalse();
        (await _dbContext.Documentos.AnyAsync(d => d.Id == documento.Id)).Should().BeTrue();
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, new AlcanceDatosServiceFalso());

        var resultado = await handler.Handle(new ObtenerDocumentoPorIdQuery(documento.Id), default);

        resultado.Should().BeNull();
    }

    [Fact]
    public async Task Una_empresa_contraparte_eliminada_impide_registrar_la_respuesta_tgss_incluso_con_acceso_total()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var empresa = new Empresa("Empresa contraparte con certificación TGSS");
        var usuarioId = Guid.NewGuid();
        var hoy = DiaDeNegocio.Hoy();
        var solicitud = new SolicitudCertificacionTgss(empresa.Id, _clienteVisible.Id, hoy, usuarioId);
        _dbContext.Empresas.Add(empresa);
        _dbContext.SolicitudesCertificacionTgss.Add(solicitud);
        await _dbContext.SaveChangesAsync();

        var repositorio = new SolicitudCertificacionTgssRepository(_dbContext);
        (await repositorio.ObtenerPorIdAsync(solicitud.Id)).Should().NotBeNull();

        empresa.MarcarComoEliminado(usuarioId);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        var handler = new RegistrarRespuestaCertificacionTgssCommandHandler(
            repositorio, new AlcanceDatosServiceFalso(),
            new CurrentUserServiceMutable { UsuarioId = usuarioId }, new AlmacenamientoConPdfMinimoFalso(), _dbContext);
        var resultado = await handler.Handle(
            new RegistrarRespuestaCertificacionTgssCommand(
                solicitud.Id, ResultadoCertificacionTgss.SinDescubiertos, hoy, "%PDF-"u8.ToArray(), "certificado.pdf"),
            CancellationToken.None);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be("CertificacionTgss.NoEncontrada");
        resultado.Error.Mensaje.Should().Be("No encontramos esta solicitud.");
        var persistida = await _dbContext.SolicitudesCertificacionTgss.AsNoTracking().SingleAsync(s => s.Id == solicitud.Id);
        persistida.Resultado.Should().BeNull();
        persistida.EvidenciaArchivoRuta.Should().BeNull();
    }

    [Fact]
    public async Task El_justificante_tgss_de_una_empresa_eliminada_no_se_entrega_ni_con_acceso_total()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var empresa = new Empresa("Empresa contraparte con justificante TGSS");
        var usuarioId = Guid.NewGuid();
        var hoy = DiaDeNegocio.Hoy();
        var solicitud = new SolicitudCertificacionTgss(empresa.Id, _clienteVisible.Id, hoy, usuarioId);
        solicitud.RegistrarRespuesta(ResultadoCertificacionTgss.SinDescubiertos, hoy, usuarioId);
        solicitud.AdjuntarEvidencia("tenant/justificante.pdf", "evidencia.pdf");
        _dbContext.Empresas.Add(empresa);
        _dbContext.SolicitudesCertificacionTgss.Add(solicitud);
        await _dbContext.SaveChangesAsync();
        var registro = new RegistroAccesoDatoSensibleFalso();
        var handler = new ObtenerJustificanteCertificacionTgssParaDescargaQueryHandler(
            new SolicitudCertificacionTgssRepository(_dbContext), new AlcanceDatosServiceFalso(),
            new CurrentUserServiceFalso(usuarioId, "Administrador"), registro);
        var consulta = new ObtenerJustificanteCertificacionTgssParaDescargaQuery(solicitud.Id);

        (await handler.Handle(consulta, CancellationToken.None)).Should().NotBeNull("control positivo: con la Empresa activa se entrega");

        empresa.MarcarComoEliminado(usuarioId);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        (await handler.Handle(consulta, CancellationToken.None)).Should().BeNull();
    }

    public async Task DisposeAsync()
    {
        await _dbContext.Database.EnsureDeletedAsync();
        await _dbContext.DisposeAsync();
    }

    [Fact]
    public async Task Devuelve_el_cliente_cuando_esta_dentro_de_la_cartera_visible()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var alcance = new AlcanceDatosServiceFalso(clienteIds: [_clienteVisible.Id]);
        var handler = new ObtenerClientePorIdQueryHandler(_dbContext, alcance, PoliticaNotaInternaPruebas.Con("GestorCae"));

        var resultado = await handler.Handle(new ObtenerClientePorIdQuery(_clienteVisible.Id), CancellationToken.None);

        resultado.Should().NotBeNull();
        resultado!.RazonSocial.Should().Be(_clienteVisible.RazonSocial);
    }

    [Fact]
    public async Task Devuelve_null_al_pedir_un_cliente_fuera_de_la_cartera_visible_aunque_exista()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        // Cartera restringida a _clienteVisible únicamente — _clienteAjeno existe
        // de verdad en la base de datos, pero no debe ser legible por este usuario.
        var alcance = new AlcanceDatosServiceFalso(clienteIds: [_clienteVisible.Id]);
        var handler = new ObtenerClientePorIdQueryHandler(_dbContext, alcance, PoliticaNotaInternaPruebas.Con("GestorCae"));

        var resultado = await handler.Handle(new ObtenerClientePorIdQuery(_clienteAjeno.Id), CancellationToken.None);

        resultado.Should().BeNull();
    }

    [Fact]
    public async Task Un_rol_sin_restriccion_ve_cualquier_cliente()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var alcance = new AlcanceDatosServiceFalso(); // todo null = sin restricción (Administrador/DireccionCae/Consulta)
        var handler = new ObtenerClientePorIdQueryHandler(_dbContext, alcance, PoliticaNotaInternaPruebas.Con("GestorCae"));

        var resultado = await handler.Handle(new ObtenerClientePorIdQuery(_clienteAjeno.Id), CancellationToken.None);

        resultado.Should().NotBeNull();
    }

    [Fact]
    public async Task Devuelve_el_documento_de_un_trabajador_dentro_de_la_cartera_visible()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var alcance = new AlcanceDatosServiceFalso(trabajadorIds: [_trabajadorVisibleId]);
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, alcance);

        var resultado = await handler.Handle(
            new ObtenerDocumentoPorIdQuery(_documentoDeTrabajadorVisible.Id), CancellationToken.None);

        resultado.Should().NotBeNull();
    }

    [Fact]
    public async Task Devuelve_null_al_pedir_el_documento_de_salud_de_un_trabajador_fuera_de_cartera()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        // Este es el caso concreto del Issue #18: sin el fix, un Gestor CAE con
        // cartera restringida a un trabajador podía leer igualmente el PDF de
        // vigilancia de la salud de un trabajador de otra cartera con solo
        // conocer/adivinar el Guid del Documento.
        var alcance = new AlcanceDatosServiceFalso(trabajadorIds: [_trabajadorVisibleId]);
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, alcance);

        var resultado = await handler.Handle(
            new ObtenerDocumentoPorIdQuery(_documentoDeTrabajadorAjeno.Id), CancellationToken.None);

        resultado.Should().BeNull();
    }

    [Fact]
    public async Task Una_cartera_vacia_no_ve_ningun_documento_de_trabajador()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        // Lista vacía = cartera sin asignar todavía (p. ej. un Gestor CAE recién
        // creado) — nunca debe confundirse con "sin restricción".
        var alcance = new AlcanceDatosServiceFalso(trabajadorIds: []);
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, alcance);

        var resultado = await handler.Handle(
            new ObtenerDocumentoPorIdQuery(_documentoDeTrabajadorVisible.Id), CancellationToken.None);

        resultado.Should().BeNull();
    }

    [Fact]
    public async Task El_historial_solo_devuelve_y_cuenta_registros_de_fichas_visibles()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var (visibles, ajenas) = await PrepararFichasHistorialAsync();
        var alcance = new AlcanceDatosServiceFalso(
            clienteIds: [visibles["Cliente"]], centroIds: [visibles["Centro"]],
            empresaIds: [visibles["Empresa"]], subcontrataIds: [visibles["Subcontrata"]],
            trabajadorIds: [visibles["Trabajador"]], vehiculoIds: [visibles["Vehiculo"]]);
        using var servicios = CrearServiciosHistorial(alcance);
        var handler = servicios.GetRequiredService<IRequestHandler<ObtenerAuditoriaQuery, ResultadoPaginado<RegistroAuditoriaListaDto>>>();
        using var serviciosTotales = CrearServiciosHistorial(new AlcanceDatosServiceFalso(), rol: "Consulta");
        var handlerTotal = serviciosTotales.GetRequiredService<IRequestHandler<ObtenerAuditoriaQuery, ResultadoPaginado<RegistroAuditoriaListaDto>>>();
        var autor = Guid.NewGuid();

        using var comprobaciones = new AssertionScope();
        foreach (var (tipo, idVisible) in visibles)
        {
            var registro = new RegistroAuditoria(tipo, idVisible, "Creado", null, null, autor, TipoActorAuditoria.Persona);
            _dbContext.RegistrosAuditoria.AddRange(
                registro,
                new RegistroAuditoria(tipo, ajenas[tipo], "Creado", null, null, autor, TipoActorAuditoria.Persona),
                new RegistroAuditoria("TipoNoRegistrado", idVisible, "Creado", null, null, autor, TipoActorAuditoria.Persona));
            await _dbContext.SaveChangesAsync();

            var consulta = new ObtenerAuditoriaQuery(tipo, UsuarioId: null, EntidadId: idVisible);
            var consultaAjena = consulta with { EntidadId = ajenas[tipo] };
            var dentro = await handler.Handle(consulta, default);
            var fuera = await handler.Handle(consultaAjena, default);
            var conAccesoTotal = await handlerTotal.Handle(consultaAjena, default);
            var inexistente = await handler.Handle(consulta with { EntidadId = Guid.NewGuid() }, default);
            var tipoNoRegistrado = await handler.Handle(consulta with { EntidadTipo = "TipoNoRegistrado" }, default);
            var sinTipo = await handler.Handle(consulta with { EntidadTipo = null }, default);

            dentro.TotalElementos.Should().Be(1, "el historial visible de {0} solo cuenta el tipo y el Id pedidos", tipo);
            dentro.Elementos.Select(r => r.Id).Should().Equal(new[] { registro.Id }, "el historial visible de {0} conserva su registro", tipo);
            inexistente.TotalElementos.Should().Be(0);
            inexistente.Elementos.Should().BeEmpty();
            fuera.Should().BeEquivalentTo(inexistente, "una ficha de {0} fuera del ámbito efectivo responde como una inexistente", tipo);
            conAccesoTotal.TotalElementos.Should().Be(1, "el rol Consulta tiene acceso total a la ficha de {0}", tipo);
            conAccesoTotal.Elementos.Select(r => r.EntidadId).Should().Equal(new[] { ajenas[tipo] });
            tipoNoRegistrado.Should().BeEquivalentTo(inexistente);
            sinTipo.Should().BeEquivalentTo(inexistente);
        }
    }

    [Theory]
    [InlineData("Estandar", NivelServicioSubcontrata.Gestionada)]
    [InlineData("1", NivelServicioSubcontrata.Gestionada)]
    [InlineData(nameof(NivelServicioSubcontrata.Supervisada), NivelServicioSubcontrata.Supervisada)]
    public async Task El_nivel_persistido_no_cambia_la_visibilidad_de_la_ficha_ni_del_historial(
        string nivelPersistido, NivelServicioSubcontrata nivelEsperado)
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var subcontrata = Empresa.CrearComoSubcontrata("Montajes del Sur", null, nivelPersistido);
        var registro = new RegistroAuditoria("Subcontrata", subcontrata.Id, "Creado", null, null, Guid.NewGuid(), TipoActorAuditoria.Persona);
        _dbContext.AddRange(subcontrata, registro);
        await _dbContext.SaveChangesAsync();

        var consultaFicha = new ObtenerSubcontrataPorIdQuery(subcontrata.Id);
        var consultaHistorial = new ObtenerAuditoriaQuery("Subcontrata", UsuarioId: null, EntidadId: subcontrata.Id);

        using var serviciosFuera = CrearServiciosHistorial(new AlcanceDatosServiceFalso(subcontrataIds: []));
        var fichaFuera = serviciosFuera.GetRequiredService<IRequestHandler<ObtenerSubcontrataPorIdQuery, SubcontrataDetalleDto?>>();
        var historialFuera = serviciosFuera.GetRequiredService<IRequestHandler<ObtenerAuditoriaQuery, ResultadoPaginado<RegistroAuditoriaListaDto>>>();
        (await fichaFuera.Handle(consultaFicha, default)).Should().BeNull();
        var fuera = await historialFuera.Handle(consultaHistorial, default);
        fuera.Elementos.Should().BeEmpty();
        fuera.TotalElementos.Should().Be(0);

        using var serviciosDentro = CrearServiciosHistorial(new AlcanceDatosServiceFalso(subcontrataIds: [subcontrata.Id]));
        var fichaDentro = serviciosDentro.GetRequiredService<IRequestHandler<ObtenerSubcontrataPorIdQuery, SubcontrataDetalleDto?>>();
        var historialDentro = serviciosDentro.GetRequiredService<IRequestHandler<ObtenerAuditoriaQuery, ResultadoPaginado<RegistroAuditoriaListaDto>>>();
        var detalle = await fichaDentro.Handle(consultaFicha, default);
        detalle.Should().NotBeNull();
        detalle!.NivelServicio.Should().Be(nivelEsperado);
        var dentro = await historialDentro.Handle(consultaHistorial, default);
        dentro.Elementos.Select(r => r.Id).Should().Equal(registro.Id);
        dentro.TotalElementos.Should().Be(1);
    }

    [Theory]
    [InlineData("Centro")]
    [InlineData("Cliente")]
    [InlineData("Empresa")]
    [InlineData("Subcontrata")]
    [InlineData("Trabajador")]
    [InlineData("Vehiculo")]
    [InlineData("Visita")]
    public async Task El_historial_de_una_ficha_dada_de_baja_esta_vacio_incluso_con_acceso_total(string tipo)
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var (visibles, _) = await PrepararFichasHistorialAsync();
        var id = visibles[tipo];
        EntidadBase ficha = tipo switch
        {
            "Centro" => await _dbContext.Centros.SingleAsync(c => c.Id == id),
            "Cliente" or "Empresa" or "Subcontrata" => await _dbContext.Empresas.SingleAsync(e => e.Id == id),
            "Trabajador" => await _dbContext.Trabajadores.SingleAsync(t => t.Id == id),
            "Vehiculo" => await _dbContext.Vehiculos.SingleAsync(v => v.Id == id),
            "Visita" => await _dbContext.Visitas.SingleAsync(v => v.Id == id),
            _ => throw new ArgumentOutOfRangeException(nameof(tipo)),
        };
        var autor = Guid.NewGuid();
        var registro = new RegistroAuditoria(tipo, id, "Creado", null, null, autor, TipoActorAuditoria.Persona);
        _dbContext.RegistrosAuditoria.Add(registro);
        await _dbContext.SaveChangesAsync();

        using var servicios = CrearServiciosHistorial(new AlcanceDatosServiceFalso(), rol: "Consulta");
        var handler = servicios.GetRequiredService<IRequestHandler<ObtenerAuditoriaQuery, ResultadoPaginado<RegistroAuditoriaListaDto>>>();
        var consulta = new ObtenerAuditoriaQuery(tipo, UsuarioId: null, EntidadId: id);
        var antes = await handler.Handle(consulta, default);
        antes.TotalElementos.Should().Be(1);
        antes.Elementos.Select(r => r.Id).Should().Equal(registro.Id);

        ficha.MarcarComoEliminado(autor);
        await _dbContext.SaveChangesAsync();

        var despues = await handler.Handle(consulta, default);
        despues.Elementos.Should().BeEmpty();
        despues.TotalElementos.Should().Be(0);
    }

    [Theory]
    [InlineData("Centro")]
    [InlineData("Cliente")]
    [InlineData("Empresa")]
    public async Task Una_visita_fuera_del_ambito_efectivo_por_un_vinculo_dado_de_baja_no_devuelve_historial(string tipoVinculo)
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var (visibles, _) = await PrepararFichasHistorialAsync();
        var centro = await _dbContext.Centros.SingleAsync(c => c.Id == visibles["Centro"]);
        EntidadBase vinculo = tipoVinculo switch
        {
            "Centro" => centro,
            "Cliente" => await _dbContext.Empresas.SingleAsync(e => e.Id == centro.ClienteId),
            "Empresa" => await _dbContext.Empresas.SingleAsync(e => e.Id == centro.EmpresaId),
            _ => throw new ArgumentOutOfRangeException(nameof(tipoVinculo)),
        };
        var visitaId = visibles["Visita"];
        var autor = Guid.NewGuid();
        var registro = new RegistroAuditoria("Visita", visitaId, "Creado", null, null, autor, TipoActorAuditoria.Persona);
        _dbContext.RegistrosAuditoria.Add(registro);
        await _dbContext.SaveChangesAsync();

        using var servicios = CrearServiciosHistorial(new AlcanceDatosServiceFalso(centroIds: [centro.Id]));
        var ficha = servicios.GetRequiredService<IRequestHandler<ObtenerVisitaPorIdQuery, VisitaDetalleDto?>>();
        var historial = servicios.GetRequiredService<IRequestHandler<ObtenerAuditoriaQuery, ResultadoPaginado<RegistroAuditoriaListaDto>>>();
        var consultaFicha = new ObtenerVisitaPorIdQuery(visitaId);
        var consultaHistorial = new ObtenerAuditoriaQuery("Visita", UsuarioId: null, EntidadId: visitaId);

        (await ficha.Handle(consultaFicha, default)).Should().NotBeNull();
        var antes = await historial.Handle(consultaHistorial, default);
        antes.TotalElementos.Should().Be(1);
        antes.Elementos.Select(r => r.Id).Should().Equal(registro.Id);

        vinculo.MarcarComoEliminado(autor);
        await _dbContext.SaveChangesAsync();

        (await ficha.Handle(consultaFicha, default)).Should().BeNull();
        var despues = await historial.Handle(consultaHistorial, default);
        despues.Elementos.Should().BeEmpty();
        despues.TotalElementos.Should().Be(0);
    }

    private async Task<(Dictionary<string, Guid> Visibles, Dictionary<string, Guid> Ajenas)> PrepararFichasHistorialAsync()
    {
        async Task<Dictionary<string, Guid>> PrepararAsync(Empresa clienteEmpresarial, Documento documento, string nombre, string placa)
        {
            var centro = await _dbContext.Centros.SingleAsync(c => c.ClienteId == clienteEmpresarial.Id);
            var empresa = new Empresa(nombre);
            var subcontrata = Empresa.CrearComoSubcontrata(nombre + " subcontratista", null, NivelServicioSubcontrata.Gestionada.ToString());
            var vehiculo = Vehiculo.DeEmpresa(empresa.Id, "Furgoneta", "Modelo", placa);
            var hoy = DiaDeNegocio.Hoy();
            var proyecto = CaeManager.Domain.Proyectos.Proyecto.Crear(clienteEmpresarial.Id, centro.Id, "Obra", hoy, null, null);
            var visita = new Visita(centro.Id, hoy, hoy, notas: null);
            _dbContext.AddRange(empresa, subcontrata, vehiculo, proyecto, visita);
            await _dbContext.SaveChangesAsync();

            return new()
            {
                ["Centro"] = centro.Id,
                ["Cliente"] = clienteEmpresarial.Id,
                ["Documento"] = documento.Id,
                ["Empresa"] = empresa.Id,
                ["Proyecto"] = proyecto.Id,
                ["Subcontrata"] = subcontrata.Id,
                ["Trabajador"] = documento.TrabajadorId!.Value,
                ["Vehiculo"] = vehiculo.Id,
                ["Visita"] = visita.Id,
            };
        }

        var visibles = await PrepararAsync(_clienteVisible, _documentoDeTrabajadorVisible, "Montajes del Sur", "1234BBB");
        var ajenas = await PrepararAsync(_clienteAjeno, _documentoDeTrabajadorAjeno, "Montajes del Norte", "5678BBB");
        return (visibles, ajenas);
    }

    private ServiceProvider CrearServiciosHistorial(IAlcanceDatosService alcance, string rol = "GestorCae")
    {
        var servicios = new ServiceCollection();
        servicios.AddApplication();
        servicios.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = TenantSeedData.IdPorDefecto });
        servicios.AddSingleton<ICurrentUserService>(new CurrentUserServiceFalso(Guid.NewGuid(), rol: rol));
        servicios.AddSingleton<IPoliticaNotaInterna>(PoliticaNotaInternaPruebas.Con(rol));
        // El historial construye todas las fichas, incluida la de Documento con sus destinatarios TEC.
        // Conservamos la autorización Inbound real y nadie administra el Tenant propietario en estas pruebas.
        servicios.AddSingleton<ICoberturaGestionInbound>(new ResponsabilidadInbound(_dbContext));
        servicios.AddSingleton<ILectorContratosVinculadosTec>(new LectorContratosVinculadosTecEnBase(_dbContext));
        servicios.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso());
        servicios.AddSingleton<IAdministradorDelTenantPropietario>(new SinAdministracionPropia());
        servicios.AddSingleton(alcance);
        servicios.AddSingleton<IAuditoriaQueryContext>(_dbContext);
        servicios.AddSingleton<ICentrosQueryContext>(_dbContext);
        servicios.AddSingleton<IDocumentosQueryContext>(_dbContext);
        servicios.AddSingleton<IEmpresasQueryContext>(_dbContext);
        servicios.AddSingleton<IGestionesQueryContext>(_dbContext);
        servicios.AddSingleton<IProyectosQueryContext>(_dbContext);
        servicios.AddSingleton<ITiposDocumentoQueryContext>(_dbContext);
        servicios.AddSingleton<ITrabajadoresQueryContext>(_dbContext);
        servicios.AddSingleton<IVehiculosQueryContext>(_dbContext);
        servicios.AddSingleton<IVisitasQueryContext>(_dbContext);
        return servicios.BuildServiceProvider();
    }

    private sealed class SinAdministracionPropia : IAdministradorDelTenantPropietario
    {
        public Task<bool> EsAdministradorEnBaseAsync(Guid usuarioId, Guid tenantId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    [Fact]
    public async Task La_documentacion_base_solo_sale_de_los_trabajadores_visibles_y_cuenta_sus_documentos()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var tipo = await _dbContext.TiposDocumento.FirstOrDefaultAsync(t => t.Nombre == "Entrega de EPI")
            ?? new TipoDocumento("Entrega de EPI", 12, true, 95, AmbitoAplicacion.Trabajador);
        if (_dbContext.Entry(tipo).State == EntityState.Detached)
            _dbContext.TiposDocumento.Add(tipo);
        await _dbContext.SaveChangesAsync();
        var trabajadorAjenoId = _documentoDeTrabajadorAjeno.TrabajadorId!.Value;
        _dbContext.Documentos.AddRange(
            Documento.DeTrabajador(_trabajadorVisibleId, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca),
            Documento.DeTrabajador(trabajadorAjenoId, tipo.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca));
        await _dbContext.SaveChangesAsync();

        var handler = new ObtenerDocumentacionBaseTrabajadoresQueryHandler(
            _dbContext, _dbContext, _dbContext, new AlcanceDatosServiceFalso(trabajadorIds: [_trabajadorVisibleId]));

        var resultado = await handler.Handle(
            new ObtenerDocumentacionBaseTrabajadoresQuery([_trabajadorVisibleId, trabajadorAjenoId]), CancellationToken.None);

        resultado.Keys.Should().Equal(_trabajadorVisibleId);
        var epi = resultado[_trabajadorVisibleId].Indicadores.Single(i => i.Tipo == TipoDocumentoBase.EntregaEpi);
        epi.Estado.Should().Be(EstadoIndicadorBase.Vigente);
        resultado[_trabajadorVisibleId].Indicadores.Where(i => i.Tipo != TipoDocumentoBase.EntregaEpi)
            .Should().OnlyContain(i => i.Estado == EstadoIndicadorBase.Falta);
    }

    [Fact]
    public async Task El_nombre_de_descarga_lleva_Apellidos_Nombre_sin_DNI_y_v2_para_el_segundo_documento_del_mismo_dia()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var segundo = Documento.DeTrabajador(
            _trabajadorVisibleId, _documentoDeTrabajadorVisible.TipoDocumentoId, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca);
        _dbContext.Documentos.Add(segundo);
        await _dbContext.SaveChangesAsync();

        var alcance = new AlcanceDatosServiceFalso(trabajadorIds: [_trabajadorVisibleId]);
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, alcance);

        var primero = await handler.Handle(new ObtenerDocumentoPorIdQuery(_documentoDeTrabajadorVisible.Id), CancellationToken.None);
        var conSufijo = await handler.Handle(new ObtenerDocumentoPorIdQuery(segundo.Id), CancellationToken.None);

        primero!.NombreArchivoDescarga.Should().StartWith("Sanchez Martin Alvaro - ").And.EndWith($"emitido {DiaDeNegocio.Hoy():yyyy-MM-dd}.pdf");
        conSufijo!.NombreArchivoDescarga.Should().EndWith($"emitido {DiaDeNegocio.Hoy():yyyy-MM-dd}_v2.pdf");
        primero.NombreArchivoDescarga.Should().NotContain("77189989B");
    }

    [Fact]
    public async Task Dos_tipos_con_el_mismo_nombre_canonico_el_mismo_dia_reciben_sufijo_distinto()
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        // «Aptitud médica» y «Reconocimiento médico» son TipoDocumentoId distintos que dan el mismo
        // componente de fichero: el ordinal debe agruparlos igual que el nombre, o chocarían.
        var tipoA = new TipoDocumento("Aptitud médica", 12, true, 90, AmbitoAplicacion.Trabajador);
        var tipoB = new TipoDocumento("Reconocimiento médico", 12, true, 91, AmbitoAplicacion.Trabajador);
        _dbContext.TiposDocumento.AddRange(tipoA, tipoB);
        await _dbContext.SaveChangesAsync();
        var docA = Documento.DeTrabajador(_trabajadorVisibleId, tipoA.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca);
        _dbContext.Documentos.Add(docA);
        await _dbContext.SaveChangesAsync();
        var docB = Documento.DeTrabajador(_trabajadorVisibleId, tipoB.Id, DiaDeNegocio.Hoy(), VigenciaDocumento.NoCaduca);
        _dbContext.Documentos.Add(docB);
        await _dbContext.SaveChangesAsync();

        var alcance = new AlcanceDatosServiceFalso(trabajadorIds: [_trabajadorVisibleId]);
        var handler = new ObtenerDocumentoPorIdQueryHandler(
            _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, _dbContext, alcance);

        var a = await handler.Handle(new ObtenerDocumentoPorIdQuery(docA.Id), CancellationToken.None);
        var b = await handler.Handle(new ObtenerDocumentoPorIdQuery(docB.Id), CancellationToken.None);

        a!.NombreArchivoDescarga.Should().Contain("Aptitud medica").And.NotContain("_v2");
        b!.NombreArchivoDescarga.Should().Contain("Aptitud medica").And.EndWith("_v2.pdf");
    }
}
