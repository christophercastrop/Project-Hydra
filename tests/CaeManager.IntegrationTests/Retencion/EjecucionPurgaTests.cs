using CaeManager.Application.Common;
using CaeManager.Application.Retencion;
using CaeManager.Domain.Asignaciones;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Retencion;
using CaeManager.Domain.Trabajadores;
using CaeManager.Domain.Visitas;
using System.Data.Common;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Retencion;

/// <summary>
/// La ejecución ya autorizada — el único punto que destruye datos
/// personales. P0-3 de Project-Hydra-Negocio/MATURITY_REVIEW.md: comprueba que
/// alcanza también a las filas soft-deleted (EstaEliminado), que antes del
/// fix quedaban invisibles tanto para detectar como para anonimizar.
/// </summary>
public class EjecucionPurgaTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly DateOnly _hoy = new(2031, 6, 1);
    private readonly Guid _usuarioAutorizador = Guid.NewGuid();

    private Guid _clienteId;
    private Guid _tipoDocumentoId;
    private Guid _centroId;

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();

        var cliente = Empresa.CrearComoCliente("Purgable Ejecucion S.L.", "B12345674", false, null, null);
        contexto.Empresas.Add(cliente);

        var empresa = new Empresa("Contrata Purgable Ejecucion S.L.", "B87654323");
        contexto.Empresas.Add(empresa);

        var tipo = new TipoDocumento("Seguro RC Ejecucion", 12, aplicaVencimientoAutomatico: true, 1, AmbitoAplicacion.Cliente, requerido: RequisitoDocumental.Si);
        contexto.TiposDocumento.Add(tipo);
        await contexto.SaveChangesAsync();

        var centro = new Centro(cliente.Id, empresa.Id, "Centro Purgable Ejecucion", "Calle Falsa 2");
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();

        _clienteId = cliente.Id;
        _tipoDocumentoId = tipo.Id;
        _centroId = centro.Id;
    }

    public async Task DisposeAsync() =>
        await BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    /// <summary>
    /// El plazo cuenta desde la fecha más tardía del cese, que aquí es el envío a la papelera, de hoy: se detecta y se
    /// ejecuta en un día que lo deja dentro del corte.
    /// </summary>
    [Fact]
    public async Task Ejecutar_anonimiza_un_trabajador_dado_de_baja_y_eliminado_logicamente()
    {
        var hoy = DiaDeNegocio.Hoy().AddYears(5).AddDays(1);
        Guid trabajadorId;
        await using (var contextoSiembra = CrearContexto())
        {
            var empresaId = await contextoSiembra.Empresas.Select(e => e.Id).FirstAsync();
            var trabajador = Trabajador.DeEmpresa(
                empresaId, "Manuel", "Moreno", "AB1234567", new DateOnly(1985, 1, 1), null, null, null);
            var fechaBaja = _hoy.AddYears(-6);
            DarDeBajaEnLaEmpresa(trabajador, fechaBaja);
            contextoSiembra.Trabajadores.Add(trabajador);
            await contextoSiembra.SaveChangesAsync();
            var asignacion = new Asignacion(trabajador.Id, _centroId, fechaBaja.AddYears(-1));
            asignacion.DarDeBaja(fechaBaja);
            contextoSiembra.Asignaciones.Add(asignacion);

            // Su asignación a una Visita guarda la foto (documento y nombre) para la exportación de extranjeros del mes.
            var visita = new Visita(_centroId, fechaBaja.AddMonths(-3), fechaBaja.AddMonths(-3), null);
            contextoSiembra.Visitas.Add(visita);
            await contextoSiembra.SaveChangesAsync();
            contextoSiembra.VisitasTrabajadores.Add(new VisitaTrabajador(visita.Id, trabajador));
            await contextoSiembra.SaveChangesAsync();

            // El caso central del hallazgo: además de dado de baja, eliminado lógicamente.
            trabajador.MarcarComoEliminado(Guid.NewGuid());
            await contextoSiembra.SaveChangesAsync();

            trabajadorId = trabajador.Id;
        }

        Guid solicitudId;
        await using (var contextoDeteccion = CrearContexto())
        {
            var servicioDeteccion = new DeteccionPurgaService(
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                new SolicitudPurgaRepository(contextoDeteccion),
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions
                {
                    AniosRetencionTrabajadores = 5
                }),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoDeteccion);

            (await servicioDeteccion.DetectarAsync(hoy)).Should().Be(1);

            var solicitud = await contextoDeteccion.SolicitudesPurga
                .SingleAsync(s => s.TipoDato == TipoDatoPurgable.TrabajadoresDadosDeBaja);
            solicitudId = solicitud.Id;
        }

        await using (var contextoAutorizacion = CrearContexto())
        {
            var solicitud = await contextoAutorizacion.SolicitudesPurga.FirstAsync(s => s.Id == solicitudId);
            solicitud.Programar(hoy, _usuarioAutorizador, hoy);
            await contextoAutorizacion.SaveChangesAsync();
        }

        await using (var contextoEjecucion = CrearContexto())
        {
            var servicioEjecucion = new EjecucionPurgaService(
                contextoEjecucion,
                contextoEjecucion,
                contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion,
                new SolicitudPurgaRepository(contextoEjecucion),
                new ExtraccionIaCacheRepository(contextoEjecucion),
                new AlmacenamientoArchivosFalso(),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoEjecucion,
                new TransaccionDeComando(contextoEjecucion),
                new EnmascaradoAuditoriaTrabajadorAnonimizado(contextoEjecucion),
                new AlertaOperativaFalsa(),
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = 5 }), NullLogger<EjecucionPurgaService>.Instance);

            var afectados = await servicioEjecucion.EjecutarAsync(solicitudId, hoy);
            afectados.Should().Be(1);
        }

        await using var contextoVerificacion = CrearContexto();
        var trabajadorAnonimizado = await contextoVerificacion.Trabajadores
            .IgnoreQueryFilters()
            .FirstAsync(t => t.Id == trabajadorId);

        trabajadorAnonimizado.EstaAnonimizado.Should().BeTrue(
            "el trabajador estaba soft-deleted pero seguía dentro del plazo de retención — debía anonimizarse igual");

        var foto = await contextoVerificacion.VisitasTrabajadores.SingleAsync(vt => vt.TrabajadorId == trabajadorId);
        foto.DocumentoIdentidad.Should().BeNull("la foto de la asignación copia un dato personal que se suprime con el Trabajador");
        foto.NombreMostrado.Should().BeNull("la foto de la asignación copia un dato personal que se suprime con el Trabajador");
        foto.EsExtranjeroCobrable.Should().BeTrue("la asignación ya se gestionó y se cobró: la marca no es dato personal");

        var solicitudEjecutada = await contextoVerificacion.SolicitudesPurga.FirstAsync(s => s.Id == solicitudId);
        solicitudEjecutada.ResultadoEjecucion.Should().Be(ResultadoEjecucionPurga.Completa,
            "anonimizar un Trabajador no tiene paso de almacenamiento externo que pueda fallar a medias");
    }

    [Fact]
    public async Task La_purga_bajo_runtime_borra_el_perfil_declarado_justo_antes_de_guardar_la_anonimizacion()
    {
        var hoy = DiaDeNegocio.Hoy();
        var fechaBaja = hoy.AddYears(-6);
        var solicitud = new SolicitudPurga(TipoDatoPurgable.TrabajadoresDadosDeBaja, 1, hoy.AddYears(-5));
        solicitud.Programar(hoy, _usuarioAutorizador, hoy);
        Guid trabajadorDeBajaId;
        Guid trabajadorConservadoId;
        PerfilTrabajador versionProgramada;
        await using (var siembra = CrearContexto())
        {
            var empresaId = await siembra.Empresas.Select(e => e.Id).FirstAsync();
            var deBaja = Trabajador.DeEmpresa(empresaId, "Manuel", "Moreno", "12345678Z");
            DarDeBajaEnLaEmpresa(deBaja, fechaBaja);
            var enActivo = Trabajador.DeEmpresa(empresaId, "Ana", "Pérez", "87654321X");
            trabajadorDeBajaId = deBaja.Id;
            trabajadorConservadoId = enActivo.Id;
            siembra.Trabajadores.AddRange(deBaja, enActivo);

            var asignacionDeBaja = new Asignacion(deBaja.Id, _centroId, fechaBaja.AddYears(-1));
            asignacionDeBaja.DarDeBaja(fechaBaja);
            siembra.Asignaciones.AddRange(asignacionDeBaja, new Asignacion(enActivo.Id, _centroId, hoy.AddYears(-1)));
            siembra.PerfilesTrabajador.Add(
                PerfilTrabajador.Declarar(enActivo.Id, "soldador", ["soldadura"], ["polvo"], "01234567890123", hoy));
            // El Trabajador del lote ya tiene una versión vigente y otra futura. La purga borra todas.
            var deAyer = PerfilTrabajador.Declarar(deBaja.Id, "montador", ["soldadura"], ["polvo"], "01234567890123", hoy.AddDays(-1));
            versionProgramada = deAyer.Cambiar("soldador", ["soldadura"], ["polvo"], "01234567890123", hoy.AddDays(1))!;
            siembra.PerfilesTrabajador.Add(deAyer);
            siembra.SolicitudesPurga.Add(solicitud);
            await siembra.SaveChangesAsync();
            siembra.PerfilesTrabajador.Add(versionProgramada);
            await siembra.SaveChangesAsync();
        }

        // Otra conexión confirma una sucesora cuando la purga ya eligió el lote y aún no guardó la anonimización.
        await using var declaracion = CrearContexto(comoRuntime: true);
        var perfilTardio = versionProgramada.Cambiar("montador", ["soldadura"], ["polvo"], "01234567890123", versionProgramada.VigenteDesde)!;
        declaracion.PerfilesTrabajador.Add(perfilTardio);
        var altaTardia = new AntesDeGuardar(ct => declaracion.SaveChangesAsync(ct));

        await using (var ejecucion = CrearContexto(comoRuntime: true, interceptorGuardado: altaTardia))
            (await CrearEjecucion(ejecucion).EjecutarAsync(solicitud.Id, hoy)).Should().Be(1);

        declaracion.Entry(perfilTardio).State.Should().Be(EntityState.Unchanged);
        await using var verificacion = CrearContexto();
        (await verificacion.PerfilesTrabajador.Select(p => p.TrabajadorId).ToListAsync())
            .Should().Equal(trabajadorConservadoId);
    }

    /// <summary>
    /// Anonimizar y enmascarar el historial de auditoría van en la misma transacción
    /// (decisión de Chris, 2026-10-15): si la función de enmascarado falla —aquí, sin
    /// Tenant en la sesión, 42501—, la anonimización del Trabajador, el borrado de
    /// su perfil y el paso de la solicitud a Ejecutada tampoco se confirman.
    /// </summary>
    [Fact]
    public async Task Si_falla_el_enmascarado_del_historial_la_anonimizacion_no_se_confirma()
    {
        Guid trabajadorId;
        await using (var contextoSiembra = CrearContexto())
        {
            var empresaId = await contextoSiembra.Empresas.Select(e => e.Id).FirstAsync();
            var trabajador = Trabajador.DeEmpresa(
                empresaId, "Manuel", "Moreno", "12345678Z", new DateOnly(1985, 1, 1), null, null, null);
            var fechaBaja = _hoy.AddYears(-6);
            DarDeBajaEnLaEmpresa(trabajador, fechaBaja);
            contextoSiembra.Trabajadores.Add(trabajador);
            await contextoSiembra.SaveChangesAsync();
            var asignacion = new Asignacion(trabajador.Id, _centroId, fechaBaja.AddYears(-1));
            asignacion.DarDeBaja(fechaBaja);
            contextoSiembra.Asignaciones.Add(asignacion);
            contextoSiembra.PerfilesTrabajador.Add(
                PerfilTrabajador.Declarar(trabajador.Id, "montador", ["soldadura"], ["polvo"], "01234567890123", DiaDeNegocio.Hoy()));
            await contextoSiembra.SaveChangesAsync();
            trabajadorId = trabajador.Id;
        }

        Guid solicitudId;
        await using (var contextoDeteccion = CrearContexto())
        {
            var servicioDeteccion = new DeteccionPurgaService(
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                new SolicitudPurgaRepository(contextoDeteccion),
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions
                {
                    AniosRetencionTrabajadores = 5
                }),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoDeteccion);

            (await servicioDeteccion.DetectarAsync(_hoy)).Should().Be(1);
            var solicitud = await contextoDeteccion.SolicitudesPurga
                .SingleAsync(s => s.TipoDato == TipoDatoPurgable.TrabajadoresDadosDeBaja);
            solicitud.Programar(_hoy, _usuarioAutorizador, _hoy);
            await contextoDeteccion.SaveChangesAsync();
            solicitudId = solicitud.Id;
        }

        await using (var contextoEjecucion = CrearContexto(tenantEnLaSesion: false))
        {
            var servicioEjecucion = new EjecucionPurgaService(
                contextoEjecucion,
                contextoEjecucion,
                contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion,
                new SolicitudPurgaRepository(contextoEjecucion),
                new ExtraccionIaCacheRepository(contextoEjecucion),
                new AlmacenamientoArchivosFalso(),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoEjecucion,
                new TransaccionDeComando(contextoEjecucion),
                new EnmascaradoAuditoriaTrabajadorAnonimizado(contextoEjecucion),
                new AlertaOperativaFalsa(),
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = 5 }), NullLogger<EjecucionPurgaService>.Instance);

            var ejecutar = () => servicioEjecucion.EjecutarAsync(solicitudId, _hoy);
            await ejecutar.Should().ThrowAsync<Npgsql.PostgresException>()
                .Where(e => e.SqlState == "42501");
        }

        await using var contextoVerificacion = CrearContexto();
        var trabajadorSinTocar = await contextoVerificacion.Trabajadores
            .IgnoreQueryFilters()
            .FirstAsync(t => t.Id == trabajadorId);
        trabajadorSinTocar.EstaAnonimizado.Should().BeFalse(
            "el enmascarado del historial falló y debía arrastrar consigo a la anonimización");
        trabajadorSinTocar.Nombre.Should().Be("Manuel");
        (await contextoVerificacion.PerfilesTrabajador.AnyAsync(p => p.TrabajadorId == trabajadorId)).Should().BeTrue();

        var solicitudSinEjecutar = await contextoVerificacion.SolicitudesPurga.FirstAsync(s => s.Id == solicitudId);
        solicitudSinEjecutar.Estado.Should().Be(EstadoSolicitudPurga.Programada);
        solicitudSinEjecutar.ResultadoEjecucion.Should().BeNull();
    }

    /// <summary>
    /// Auditoría Módulo 5, hallazgo crítico 9/9: Trabajador.Anonimizar vaciaba
    /// el Dni a '' en vez de a null, y el índice único (TenantId, Dni) no
    /// tenía filtro. Con dos trabajadores del mismo tenant purgables en la
    /// MISMA ejecución, el SaveChangesAsync único de EjecucionPurgaService
    /// (todo el lote en una transacción) chocaba con un 23505 al llegar al
    /// segundo — la purga entera fallaba, no solo el segundo trabajador.
    /// </summary>
    [Fact]
    public async Task Ejecutar_anonimiza_dos_trabajadores_purgables_del_mismo_tenant_en_la_misma_ejecucion()
    {
        var fechaBaja = _hoy.AddYears(-6);
        Guid primeroId, segundoId;

        await using (var contextoSiembra = CrearContexto())
        {
            var empresaId = await contextoSiembra.Empresas.Select(e => e.Id).FirstAsync();

            var primero = Trabajador.DeEmpresa(
                empresaId, "Manuel", "Moreno", "12345678Z", new DateOnly(1985, 1, 1), null, null, null);
            var segundo = Trabajador.DeEmpresa(
                empresaId, "Pedro", "Gómez", "87654321X", new DateOnly(1988, 3, 20), null, null, null);
            DarDeBajaEnLaEmpresa(primero, fechaBaja);
            DarDeBajaEnLaEmpresa(segundo, fechaBaja);
            contextoSiembra.Trabajadores.AddRange(primero, segundo);
            await contextoSiembra.SaveChangesAsync();

            var asignacionPrimero = new Asignacion(primero.Id, _centroId, fechaBaja.AddYears(-1));
            asignacionPrimero.DarDeBaja(fechaBaja);
            var asignacionSegundo = new Asignacion(segundo.Id, _centroId, fechaBaja.AddYears(-1));
            asignacionSegundo.DarDeBaja(fechaBaja);
            contextoSiembra.Asignaciones.AddRange(asignacionPrimero, asignacionSegundo);
            await contextoSiembra.SaveChangesAsync();

            primeroId = primero.Id;
            segundoId = segundo.Id;
        }

        Guid solicitudId;
        await using (var contextoDeteccion = CrearContexto())
        {
            var servicioDeteccion = new DeteccionPurgaService(
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                contextoDeteccion,
                new SolicitudPurgaRepository(contextoDeteccion),
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions
                {
                    AniosRetencionTrabajadores = 5
                }),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoDeteccion);

            await servicioDeteccion.DetectarAsync(_hoy);

            var solicitud = await contextoDeteccion.SolicitudesPurga
                .SingleAsync(s => s.TipoDato == TipoDatoPurgable.TrabajadoresDadosDeBaja);
            solicitud.RegistrosAfectados.Should().Be(2, "los dos trabajadores cumplen el mismo plazo");
            solicitudId = solicitud.Id;
        }

        await using (var contextoAutorizacion = CrearContexto())
        {
            var solicitud = await contextoAutorizacion.SolicitudesPurga.FirstAsync(s => s.Id == solicitudId);
            solicitud.Programar(_hoy, _usuarioAutorizador, _hoy);
            await contextoAutorizacion.SaveChangesAsync();
        }

        await using (var contextoEjecucion = CrearContexto())
        {
            var servicioEjecucion = new EjecucionPurgaService(
                contextoEjecucion,
                contextoEjecucion,
                contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion,
                new SolicitudPurgaRepository(contextoEjecucion),
                new ExtraccionIaCacheRepository(contextoEjecucion),
                new AlmacenamientoArchivosFalso(),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoEjecucion,
                new TransaccionDeComando(contextoEjecucion),
                new EnmascaradoAuditoriaTrabajadorAnonimizado(contextoEjecucion),
                new AlertaOperativaFalsa(),
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = 5 }), NullLogger<EjecucionPurgaService>.Instance);

            // Antes de la corrección, esto lanzaba DbUpdateException (23505)
            // al llegar al segundo trabajador y tumbaba la purga entera.
            var afectados = await servicioEjecucion.EjecutarAsync(solicitudId, _hoy);
            afectados.Should().Be(2);
        }

        await using var contextoVerificacion = CrearContexto();
        var primero_ = await contextoVerificacion.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == primeroId);
        var segundo_ = await contextoVerificacion.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == segundoId);

        primero_.EstaAnonimizado.Should().BeTrue();
        primero_.Dni.Should().BeNull();
        segundo_.EstaAnonimizado.Should().BeTrue();
        segundo_.Dni.Should().BeNull();
    }

    /// <summary>
    /// Siembra un Documento de Cliente ya vencido y con archivo adjunto, más
    /// la solicitud de purga que lo alcanza, ya autorizada. Devuelve los dos
    /// identificadores que los casos necesitan comprobar.
    /// </summary>
    private async Task<(Guid DocumentoId, Guid SolicitudId)> SembrarDocumentoPurgableAsync(string archivoUrl)
    {
        await using var contexto = CrearContexto();

        var documento = Documento.DeCliente(
            _clienteId, _tipoDocumentoId,
            fechaEmision: _hoy.AddYears(-7),
            vigencia: VigenciaDocumento.VenceEl(_hoy.AddYears(-6)),
            archivoUrl: archivoUrl);
        contexto.Documentos.Add(documento);

        // R4: la solicitud de Documentos purga solo la lista que se propuso al detectarla.
        var (solicitud, propuestos) = SolicitudPurga.DeDocumentos([documento.Id], _hoy.AddYears(-5));
        contexto.SolicitudesPurga.Add(solicitud);
        contexto.DocumentosPropuestosPurga.AddRange(propuestos);
        await contexto.SaveChangesAsync();

        solicitud.Programar(_hoy, _usuarioAutorizador, _hoy);
        await contexto.SaveChangesAsync();

        return (documento.Id, solicitud.Id);
    }

    [Fact]
    public async Task Si_no_se_puede_borrar_el_archivo_el_documento_no_se_da_por_purgado()
    {
        // El orden anterior anonimizaba primero y borraba después: al fallar el
        // borrado, la fila quedaba marcada como anonimizada y sin ArchivoUrl,
        // el PDF seguía en almacenamiento y ya nada sabía qué había que borrar.
        // Un reconocimiento médico conservado para siempre y declarado
        // suprimido. Este caso fija que un borrado fallido deja el documento
        // intacto y localizable, para que un reintento posterior lo alcance.
        var (documentoId, solicitudId) = await SembrarDocumentoPurgableAsync("tenant/medico.pdf");

        var alertas = new AlertaOperativaFalsa();
        await using (var contextoEjecucion = CrearContexto())
        {
            var servicioEjecucion = new EjecucionPurgaService(
                contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion,
                new SolicitudPurgaRepository(contextoEjecucion),
                new ExtraccionIaCacheRepository(contextoEjecucion),
                new AlmacenamientoArchivosFalso(fallaAlEliminar: true),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoEjecucion,
                new TransaccionDeComando(contextoEjecucion),
                new EnmascaradoAuditoriaTrabajadorAnonimizado(contextoEjecucion),
                alertas,
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = 5 }), NullLogger<EjecucionPurgaService>.Instance);

            var afectados = await servicioEjecucion.EjecutarAsync(solicitudId, _hoy);
            afectados.Should().Be(0, "no se purgó nada: el archivo sigue estando");
        }

        await using var contextoVerificacion = CrearContexto();
        var documento = await contextoVerificacion.Documentos
            .IgnoreQueryFilters()
            .FirstAsync(d => d.Id == documentoId);

        documento.EstaAnonimizado.Should().BeFalse(
            "declararlo purgado con su PDF todavía en almacenamiento sería conformidad falsa");
        documento.ArchivoUrl.Should().Be("tenant/medico.pdf",
            "sin la referencia, ningún reintento posterior podría encontrar el archivo superviviente");

        alertas.Alertas.Should().ContainSingle()
            .Which.Nivel.Should().Be(NivelAlertaOperativa.Critica,
                "la solicitud ya quedó marcada como ejecutada, así que nadie reintentará esto solo");

        // Opción 4 (decisión de producto 2026-09-11): "Ejecutada" no equivale
        // a "completa". El resultado durable de la ejecución debe distinguir
        // este caso, con trazabilidad mínima del candidato que falló.
        var solicitud = await contextoVerificacion.SolicitudesPurga.FirstAsync(s => s.Id == solicitudId);
        solicitud.ResultadoEjecucion.Should().Be(ResultadoEjecucionPurga.ConIncidencias);
        solicitud.CandidatosEnEjecucion.Should().Be(1);
        solicitud.SuprimidosEnEjecucion.Should().Be(0);
        solicitud.FallidosEnEjecucion.Should().Be(1);

        var incidencia = await contextoVerificacion.IncidenciasPurga.SingleAsync(i => i.SolicitudPurgaId == solicitudId);
        incidencia.ObjetivoId.Should().Be(documentoId);
        incidencia.Tipo.Should().Be(TipoIncidenciaPurga.FalloEliminacionArchivo);
    }

    [Fact]
    public async Task Un_documento_vencido_se_anonimiza_y_pierde_su_archivo()
    {
        // Control positivo del caso anterior: sin él, un servicio que no
        // purgara nunca nada también pasaría aquel.
        var (documentoId, solicitudId) = await SembrarDocumentoPurgableAsync("tenant/medico.pdf");

        var alertas = new AlertaOperativaFalsa();
        await using (var contextoEjecucion = CrearContexto())
        {
            var servicioEjecucion = new EjecucionPurgaService(
                contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion,
                new SolicitudPurgaRepository(contextoEjecucion),
                new ExtraccionIaCacheRepository(contextoEjecucion),
                new AlmacenamientoArchivosFalso(),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoEjecucion,
                new TransaccionDeComando(contextoEjecucion),
                new EnmascaradoAuditoriaTrabajadorAnonimizado(contextoEjecucion),
                alertas,
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = 5 }), NullLogger<EjecucionPurgaService>.Instance);

            (await servicioEjecucion.EjecutarAsync(solicitudId, _hoy)).Should().Be(1);
        }

        await using var contextoVerificacion = CrearContexto();
        var documento = await contextoVerificacion.Documentos
            .IgnoreQueryFilters()
            .FirstAsync(d => d.Id == documentoId);

        documento.EstaAnonimizado.Should().BeTrue();
        documento.ArchivoUrl.Should().BeNull();
        alertas.Alertas.Should().BeEmpty();

        var solicitud = await contextoVerificacion.SolicitudesPurga.FirstAsync(s => s.Id == solicitudId);
        solicitud.ResultadoEjecucion.Should().Be(ResultadoEjecucionPurga.Completa);
        solicitud.CandidatosEnEjecucion.Should().Be(1);
        solicitud.SuprimidosEnEjecucion.Should().Be(1);
        solicitud.FallidosEnEjecucion.Should().Be(0);

        (await contextoVerificacion.IncidenciasPurga.AnyAsync(i => i.SolicitudPurgaId == solicitudId))
            .Should().BeFalse("una ejecución completa no deja incidencias");
    }

    /// <summary>
    /// R4 (decisión del 2026-11-18): la ejecución purga la lista que propuso la detección y nada más. Un Documento que
    /// también ha cumplido su plazo, pero no estaba en la propuesta (subido después, o alcanzado al acortar un plazo),
    /// espera a una propuesta nueva: una solicitud abierta nunca se amplía.
    /// </summary>
    [Fact]
    public async Task La_ejecucion_no_purga_un_Documento_que_no_estaba_en_la_propuesta()
    {
        var (propuestoId, solicitudId) = await SembrarDocumentoPurgableAsync("tenant/propuesto.pdf");

        Guid fueraId;
        await using (var contexto = CrearContexto())
        {
            var fuera = Documento.DeCliente(
                _clienteId, _tipoDocumentoId,
                fechaEmision: _hoy.AddYears(-9),
                vigencia: VigenciaDocumento.VenceEl(_hoy.AddYears(-8)),
                archivoUrl: "tenant/fuera.pdf");
            contexto.Documentos.Add(fuera);
            await contexto.SaveChangesAsync();
            fueraId = fuera.Id;
        }

        await using (var contextoEjecucion = CrearContexto())
        {
            var servicioEjecucion = new EjecucionPurgaService(
                contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion, contextoEjecucion,
                new SolicitudPurgaRepository(contextoEjecucion),
                new ExtraccionIaCacheRepository(contextoEjecucion),
                new AlmacenamientoArchivosFalso(),
                new TenantActualAmbiental { TenantId = _tenant },
                contextoEjecucion,
                new TransaccionDeComando(contextoEjecucion),
                new EnmascaradoAuditoriaTrabajadorAnonimizado(contextoEjecucion),
                new AlertaOperativaFalsa(),
                Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = 5 }), NullLogger<EjecucionPurgaService>.Instance);

            (await servicioEjecucion.EjecutarAsync(solicitudId, _hoy)).Should().Be(1);
        }

        await using var contextoVerificacion = CrearContexto();
        (await contextoVerificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == propuestoId))
            .EstaAnonimizado.Should().BeTrue();
        var noPropuesto = await contextoVerificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == fueraId);
        noPropuesto.EstaAnonimizado.Should().BeFalse("no estaba en la lista de la solicitud");
        noPropuesto.ArchivoUrl.Should().Be("tenant/fuera.pdf");
    }

    /// <summary>
    /// La lista propuesta es el tope, no la orden: la ejecución vuelve a aplicar el criterio con las fechas de hoy.
    /// Si entre la detección y la ejecución se corrige la vigencia del Documento y ya no ha cumplido su plazo, se
    /// conserva. El desvío va siempre hacia conservar (R4).
    /// </summary>
    [Fact]
    public async Task Un_Documento_propuesto_cuya_vigencia_se_corrige_antes_de_ejecutar_se_conserva()
    {
        var documentoId = await SembrarDocumentoAsync(
            _hoy.AddYears(-7), _hoy.AddYears(-6), "tenant/corregido.pdf");
        var solicitudId = await DetectarYProgramarDocumentosAsync([documentoId]);

        await using (var contexto = CrearContexto())
        {
            var documento = await contexto.Documentos.SingleAsync(d => d.Id == documentoId);
            documento.CorregirVigencia(documento.FechaEmision, VigenciaDocumento.VenceEl(_hoy.AddYears(-1)));
            await contexto.SaveChangesAsync();
        }

        await using (var contextoEjecucion = CrearContexto())
        {
            (await CrearEjecucion(contextoEjecucion).EjecutarAsync(solicitudId, _hoy))
                .Should().Be(0, "con la vigencia corregida el Documento aún no ha cumplido su plazo");
        }

        await using var contextoVerificacion = CrearContexto();
        var conservado = await contextoVerificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == documentoId);
        conservado.EstaAnonimizado.Should().BeFalse();
        conservado.ArchivoUrl.Should().Be("tenant/corregido.pdf");
    }

    /// <summary>
    /// El cese del Trabajador inicia el plazo de sus Documentos aunque sigan vigentes, con la traducción a SQL real. De
    /// los dos propuestos, el del Trabajador que reingresa antes de ejecutar se conserva, y el de quien terminó sus
    /// Asignaciones pero sigue contratado no llega a proponerse.
    /// </summary>
    [Fact]
    public async Task El_Documento_vigente_de_un_Trabajador_cesado_se_propone_y_un_reingreso_lo_conserva()
    {
        var cese = _hoy.AddYears(-6);
        Guid tipoId, cesadoId, reingresaId, contratadoId;
        await using (var contexto = CrearContexto())
        {
            var empresaId = await contexto.Empresas.Select(e => e.Id).FirstAsync();
            var tipo = new TipoDocumento(
                "Formación del cese", 12, aplicaVencimientoAutomatico: false, 2, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
            var cesado = Trabajador.DeEmpresa(empresaId, "Manuel", "Moreno", "AB1234567", new DateOnly(1985, 1, 1), null, null, null);
            var reingresa = Trabajador.DeEmpresa(empresaId, "Lucía", "Vidal", "AB1234568", new DateOnly(1986, 1, 1), null, null, null);
            var contratado = Trabajador.DeEmpresa(empresaId, "Pablo", "Soler", "AB1234569", new DateOnly(1987, 1, 1), null, null, null);
            foreach (var trabajador in new[] { cesado, reingresa })
                trabajador.ActualizarFicha(null, null, trabajador.FechaNacimiento, null, null, null, cese, null, null, null, null);
            contexto.TiposDocumento.Add(tipo);
            contexto.Trabajadores.AddRange(cesado, reingresa, contratado);
            await contexto.SaveChangesAsync();
            (tipoId, cesadoId, reingresaId, contratadoId) = (tipo.Id, cesado.Id, reingresa.Id, contratado.Id);

            foreach (var id in new[] { cesadoId, reingresaId, contratadoId })
            {
                var asignacion = new Asignacion(id, _centroId, cese.AddYears(-1));
                asignacion.DarDeBaja(cese);
                contexto.Asignaciones.Add(asignacion);
            }
            await contexto.SaveChangesAsync();
        }

        Guid delCesado, delQueReingresa;
        await using (var contexto = CrearContexto())
        {
            var documentos = new[] { cesadoId, reingresaId, contratadoId }.Select(id => Documento.DeTrabajador(
                id, tipoId, cese.AddMonths(-1), VigenciaDocumento.VenceEl(_hoy.AddYears(1)), $"tenant/{id}.pdf")).ToArray();
            contexto.Documentos.AddRange(documentos);
            await contexto.SaveChangesAsync();
            (delCesado, delQueReingresa) = (documentos[0].Id, documentos[1].Id);
        }

        var solicitudId = await DetectarYProgramarDocumentosAsync([delCesado, delQueReingresa]);

        await using (var contexto = CrearContexto())
        {
            contexto.Asignaciones.Add(new Asignacion(reingresaId, _centroId, _hoy.AddDays(-1)));
            await contexto.SaveChangesAsync();
        }

        await using (var contextoEjecucion = CrearContexto())
            (await CrearEjecucion(contextoEjecucion).EjecutarAsync(solicitudId, _hoy)).Should().Be(1);

        await using var verificacion = CrearContexto();
        (await verificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == delCesado)).EstaAnonimizado.Should().BeTrue();
        (await verificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == delQueReingresa)).EstaAnonimizado.Should().BeFalse();
    }

    /// <summary>
    /// Alargar el plazo del Tenant propietario después de la detección protege lo propuesto que, con el plazo nuevo,
    /// todavía no lo ha cumplido: la ejecución lee el plazo de hoy, no el de la detección.
    /// </summary>
    [Fact]
    public async Task Alargar_el_plazo_del_Tenant_despues_de_la_deteccion_conserva_lo_propuesto()
    {
        await using (var contexto = CrearContexto())
        {
            var parametros = new ParametroSistema(30, 15);
            parametros.FijarPlazoRetencionDocumentos(1);
            contexto.ParametrosSistema.Add(parametros);
            await contexto.SaveChangesAsync();
        }

        // Vencido hace dos años: con 1 año de plazo se propone; con 5, no.
        var documentoId = await SembrarDocumentoAsync(
            _hoy.AddYears(-7), _hoy.AddYears(-2), "tenant/alargado.pdf");
        var solicitudId = await DetectarYProgramarDocumentosAsync([documentoId]);

        await using (var contexto = CrearContexto())
        {
            var parametros = await contexto.ParametrosSistema.SingleAsync();
            parametros.FijarPlazoRetencionDocumentos(5);
            await contexto.SaveChangesAsync();
        }

        await using (var contextoEjecucion = CrearContexto())
        {
            (await CrearEjecucion(contextoEjecucion).EjecutarAsync(solicitudId, _hoy))
                .Should().Be(0, "con el plazo alargado a 5 años el Documento aún no lo ha cumplido");
        }

        await using var contextoVerificacion = CrearContexto();
        var conservado = await contextoVerificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == documentoId);
        conservado.EstaAnonimizado.Should().BeFalse();
        conservado.ArchivoUrl.Should().Be("tenant/alargado.pdf");
    }

    /// <summary>
    /// La lista de una solicitud cancelada no cuenta para otra del mismo Tenant propietario: la ejecución purga solo
    /// lo propuesto en la solicitud que ejecuta, aunque lo de la cancelada también haya cumplido su plazo.
    /// </summary>
    [Fact]
    public async Task La_lista_de_una_solicitud_cancelada_no_se_purga_al_ejecutar_otra_del_mismo_Tenant()
    {
        var deLaCanceladaId = await SembrarDocumentoAsync(
            _hoy.AddYears(-8), _hoy.AddYears(-7), "tenant/cancelada.pdf");
        var deLaProgramadaId = await SembrarDocumentoAsync(
            _hoy.AddYears(-8), _hoy.AddYears(-7), "tenant/programada.pdf");

        Guid canceladaId, programadaId;
        await using (var contexto = CrearContexto())
        {
            var (cancelada, propuestosCancelada) = SolicitudPurga.DeDocumentos([deLaCanceladaId], _hoy.AddYears(-5));
            contexto.SolicitudesPurga.Add(cancelada);
            contexto.DocumentosPropuestosPurga.AddRange(propuestosCancelada);
            await contexto.SaveChangesAsync();
            cancelada.Cancelar("El Tenant propietario pidió conservarlo.");
            await contexto.SaveChangesAsync();

            var (programada, propuestosProgramada) = SolicitudPurga.DeDocumentos([deLaProgramadaId], _hoy.AddYears(-5));
            contexto.SolicitudesPurga.Add(programada);
            contexto.DocumentosPropuestosPurga.AddRange(propuestosProgramada);
            await contexto.SaveChangesAsync();
            programada.Programar(_hoy, _usuarioAutorizador, _hoy);
            await contexto.SaveChangesAsync();

            canceladaId = cancelada.Id;
            programadaId = programada.Id;
        }

        await using (var contextoEjecucion = CrearContexto())
        {
            (await CrearEjecucion(contextoEjecucion).EjecutarAsync(programadaId, _hoy)).Should().Be(1);
        }

        await using var contextoVerificacion = CrearContexto();
        (await contextoVerificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == deLaProgramadaId))
            .EstaAnonimizado.Should().BeTrue();
        var deLaCancelada = await contextoVerificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == deLaCanceladaId);
        deLaCancelada.EstaAnonimizado.Should().BeFalse("solo estaba en la lista de la solicitud cancelada");
        deLaCancelada.ArchivoUrl.Should().Be("tenant/cancelada.pdf");
        (await contextoVerificacion.SolicitudesPurga.SingleAsync(s => s.Id == canceladaId))
            .Estado.Should().Be(EstadoSolicitudPurga.Cancelada);
    }

    /// <summary>
    /// Una solicitud de Documentos anterior al plazo por Tenant propietario no guarda la lista de lo propuesto. Falla
    /// cerrada: no purga nada, no se cierra como ejecutada y lo dice con un error explícito, que el comando devuelve
    /// como <c>SolicitudPurga.NoEjecutable</c>.
    /// </summary>
    [Fact]
    public async Task Una_solicitud_de_Documentos_sin_lista_de_propuestos_no_se_ejecuta()
    {
        var documentoId = await SembrarDocumentoAsync(
            _hoy.AddYears(-8), _hoy.AddYears(-7), "tenant/sin-lista.pdf");

        Guid solicitudId;
        await using (var contexto = CrearContexto())
        {
            var solicitud = new SolicitudPurga(TipoDatoPurgable.Documentos, 1, _hoy.AddYears(-5));
            contexto.SolicitudesPurga.Add(solicitud);
            await contexto.SaveChangesAsync();
            solicitud.Programar(_hoy, _usuarioAutorizador, _hoy);
            await contexto.SaveChangesAsync();
            solicitudId = solicitud.Id;
        }

        await using (var contextoEjecucion = CrearContexto())
        {
            var ejecutar = () => CrearEjecucion(contextoEjecucion).EjecutarAsync(solicitudId, _hoy);
            (await ejecutar.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should().Be(EjecucionPurgaService.SinListaDePropuestos);
        }

        await using var contextoVerificacion = CrearContexto();
        var sinEjecutar = await contextoVerificacion.SolicitudesPurga.SingleAsync(s => s.Id == solicitudId);
        sinEjecutar.Estado.Should().Be(EstadoSolicitudPurga.Programada);
        sinEjecutar.ResultadoEjecucion.Should().BeNull();
        var documento = await contextoVerificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == documentoId);
        documento.EstaAnonimizado.Should().BeFalse();
        documento.ArchivoUrl.Should().Be("tenant/sin-lista.pdf");
    }

    /// <summary>Terminar la Asignación no es un cese: quien sigue contratado conserva sus datos aunque haya una propuesta autorizada.</summary>
    [Fact]
    public async Task Un_Trabajador_contratado_con_la_Asignacion_terminada_antes_del_corte_no_se_anonimiza()
    {
        var trabajadorId = await SembrarTrabajadorAsync("12345678Z", _hoy.AddYears(-6), conBajaEnLaEmpresa: false);
        var solicitudId = await SembrarSolicitudDeTrabajadoresProgramadaAsync(registrosAfectados: 1);

        await using (var contextoEjecucion = CrearContexto())
            (await CrearEjecucion(contextoEjecucion).EjecutarAsync(solicitudId, _hoy)).Should().Be(0);

        await using var contextoVerificacion = CrearContexto();
        var trabajador = await contextoVerificacion.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == trabajadorId);
        trabajador.EstaAnonimizado.Should().BeFalse();
        trabajador.Nombre.Should().Be("Manuel");
        trabajador.Apellidos.Should().Be("Moreno");
        trabajador.Dni.Should().Be("12345678Z");
        (await contextoVerificacion.SolicitudesPurga.SingleAsync(s => s.Id == solicitudId))
            .CandidatosEnEjecucion.Should().Be(0);
    }

    /// <summary>
    /// La ejecución vuelve a aplicar el criterio: una Visita añadida después de proponer, que termina pasado el corte,
    /// deja fuera a su Trabajador. El otro propuesto se anonimiza.
    /// </summary>
    [Fact]
    public async Task Una_Visita_anadida_despues_de_proponer_excluye_a_su_Trabajador_de_la_ejecucion()
    {
        var conVisita = await SembrarTrabajadorAsync("12345678Z", _hoy.AddYears(-6), conBajaEnLaEmpresa: true);
        var sinVisita = await SembrarTrabajadorAsync("87654321X", _hoy.AddYears(-6), conBajaEnLaEmpresa: true);
        var solicitudId = await SembrarSolicitudDeTrabajadoresProgramadaAsync(registrosAfectados: 2);
        await SembrarVisitaAsync(conVisita, _hoy.AddYears(-5).AddDays(1));

        await using (var contextoEjecucion = CrearContexto())
            (await CrearEjecucion(contextoEjecucion).EjecutarAsync(solicitudId, _hoy)).Should().Be(1);

        await using var verificacion = CrearContexto();
        var conservado = await verificacion.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == conVisita);
        conservado.EstaAnonimizado.Should().BeFalse();
        conservado.Dni.Should().Be("12345678Z");
        (await verificacion.Trabajadores.IgnoreQueryFilters().SingleAsync(t => t.Id == sinVisita)).EstaAnonimizado.Should().BeTrue();
    }

    /// <summary>Lo mismo en Documentos: el vigente de un Trabajador cesado se conserva si su última Visita acaba tras el corte.</summary>
    [Fact]
    public async Task Una_Visita_anadida_despues_de_proponer_conserva_los_Documentos_del_Trabajador()
    {
        var cese = _hoy.AddYears(-6);
        var conVisita = await SembrarTrabajadorAsync("12345678Z", cese, conBajaEnLaEmpresa: true);
        var sinVisita = await SembrarTrabajadorAsync("87654321X", cese, conBajaEnLaEmpresa: true);
        Guid delQueVisita, delOtro;
        await using (var contexto = CrearContexto())
        {
            var tipo = new TipoDocumento(
                "Formación de la Visita", 12, aplicaVencimientoAutomatico: false, 2, AmbitoAplicacion.Trabajador, requerido: RequisitoDocumental.Si);
            contexto.TiposDocumento.Add(tipo);
            await contexto.SaveChangesAsync();
            var documentos = new[] { conVisita, sinVisita }.Select(id => Documento.DeTrabajador(
                id, tipo.Id, cese.AddMonths(-1), VigenciaDocumento.VenceEl(_hoy.AddYears(1)), $"tenant/{id}.pdf")).ToArray();
            contexto.Documentos.AddRange(documentos);
            await contexto.SaveChangesAsync();
            (delQueVisita, delOtro) = (documentos[0].Id, documentos[1].Id);
        }

        var solicitudId = await DetectarYProgramarDocumentosAsync([delQueVisita, delOtro]);
        await SembrarVisitaAsync(conVisita, _hoy.AddYears(-5).AddDays(1));

        await using (var contextoEjecucion = CrearContexto())
            (await CrearEjecucion(contextoEjecucion).EjecutarAsync(solicitudId, _hoy)).Should().Be(1);

        await using var verificacion = CrearContexto();
        (await verificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == delQueVisita)).EstaAnonimizado.Should().BeFalse();
        (await verificacion.Documentos.IgnoreQueryFilters().SingleAsync(d => d.Id == delOtro)).EstaAnonimizado.Should().BeTrue();
    }

    private async Task SembrarVisitaAsync(Guid trabajadorId, DateOnly fechaFin)
    {
        await using var contexto = CrearContexto();
        var visita = new Visita(_centroId, fechaFin, fechaFin, null);
        contexto.Visitas.Add(visita);
        await contexto.SaveChangesAsync();
        contexto.VisitasTrabajadores.Add(new VisitaTrabajador(visita.Id, trabajadorId));
        await contexto.SaveChangesAsync();
    }

    /// <summary>
    /// La propuesta de Trabajadores guarda cuántos eran, no quiénes. Con uno más que cumple la regla no se anonimiza a
    /// nadie y la solicitud sigue Programada, para cancelarla y volver a detectar.
    /// </summary>
    [Fact]
    public async Task Con_mas_Trabajadores_que_los_que_registro_la_propuesta_no_se_ejecuta()
    {
        await SembrarTrabajadorAsync("12345678Z", _hoy.AddYears(-6), conBajaEnLaEmpresa: true);
        await SembrarTrabajadorAsync("87654321X", _hoy.AddYears(-6), conBajaEnLaEmpresa: true);
        var solicitudId = await SembrarSolicitudDeTrabajadoresProgramadaAsync(registrosAfectados: 1);

        await using (var contextoEjecucion = CrearContexto())
        {
            var ejecutar = () => CrearEjecucion(contextoEjecucion).EjecutarAsync(solicitudId, _hoy);
            (await ejecutar.Should().ThrowAsync<InvalidOperationException>())
                .Which.Message.Should().Be(EjecucionPurgaService.MasTrabajadoresQueLosPropuestos);
        }

        await using var contextoVerificacion = CrearContexto();
        var sinEjecutar = await contextoVerificacion.SolicitudesPurga.SingleAsync(s => s.Id == solicitudId);
        sinEjecutar.Estado.Should().Be(EstadoSolicitudPurga.Programada);
        sinEjecutar.ResultadoEjecucion.Should().BeNull();
        (await contextoVerificacion.Trabajadores.IgnoreQueryFilters().Select(t => t.Dni).ToListAsync())
            .Should().BeEquivalentTo("12345678Z", "87654321X");
    }

    /// <summary>Un Trabajador con su única Asignación terminada en <paramref name="fecha"/>, con o sin baja ese día en la Empresa.</summary>
    private async Task<Guid> SembrarTrabajadorAsync(string dni, DateOnly fecha, bool conBajaEnLaEmpresa)
    {
        await using var contexto = CrearContexto();
        var empresaId = await contexto.Empresas.Select(e => e.Id).FirstAsync();
        var trabajador = Trabajador.DeEmpresa(empresaId, "Manuel", "Moreno", dni);
        if (conBajaEnLaEmpresa) DarDeBajaEnLaEmpresa(trabajador, fecha);
        contexto.Trabajadores.Add(trabajador);
        await contexto.SaveChangesAsync();
        var asignacion = new Asignacion(trabajador.Id, _centroId, fecha.AddYears(-1));
        asignacion.DarDeBaja(fecha);
        contexto.Asignaciones.Add(asignacion);
        await contexto.SaveChangesAsync();
        return trabajador.Id;
    }

    private async Task<Guid> SembrarSolicitudDeTrabajadoresProgramadaAsync(int registrosAfectados)
    {
        await using var contexto = CrearContexto();
        var solicitud = new SolicitudPurga(TipoDatoPurgable.TrabajadoresDadosDeBaja, registrosAfectados, _hoy.AddYears(-5));
        solicitud.Programar(_hoy, _usuarioAutorizador, _hoy);
        contexto.SolicitudesPurga.Add(solicitud);
        await contexto.SaveChangesAsync();
        return solicitud.Id;
    }

    private async Task<Guid> SembrarDocumentoAsync(DateOnly fechaEmision, DateOnly vencimiento, string archivoUrl)
    {
        await using var contexto = CrearContexto();
        var documento = Documento.DeCliente(
            _clienteId, _tipoDocumentoId,
            fechaEmision: fechaEmision,
            vigencia: VigenciaDocumento.VenceEl(vencimiento),
            archivoUrl: archivoUrl);
        contexto.Documentos.Add(documento);
        await contexto.SaveChangesAsync();
        return documento.Id;
    }

    /// <summary>
    /// Pasa por la detección real, comprueba que propuso justo <paramref name="esperados"/> y programa la solicitud
    /// para hoy, como haría quien la autoriza.
    /// </summary>
    private async Task<Guid> DetectarYProgramarDocumentosAsync(IReadOnlyCollection<Guid> esperados)
    {
        await using var contexto = CrearContexto();
        var deteccion = new DeteccionPurgaService(
            contexto, contexto, contexto, contexto, contexto, contexto,
            new SolicitudPurgaRepository(contexto),
            Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions()),
            new TenantActualAmbiental { TenantId = _tenant },
            contexto);
        await deteccion.DetectarAsync(_hoy);

        var solicitud = await contexto.SolicitudesPurga.SingleAsync(s => s.TipoDato == TipoDatoPurgable.Documentos);
        (await contexto.DocumentosPropuestosPurga
                .Where(p => p.SolicitudPurgaId == solicitud.Id)
                .Select(p => p.DocumentoId)
                .ToListAsync())
            .Should().BeEquivalentTo(esperados);

        solicitud.Programar(_hoy, _usuarioAutorizador, _hoy);
        await contexto.SaveChangesAsync();
        return solicitud.Id;
    }

    /// <summary>La baja en la Empresa es el cese; terminar la Asignación no basta.</summary>
    private static void DarDeBajaEnLaEmpresa(Trabajador trabajador, DateOnly fecha) =>
        trabajador.ActualizarFicha(null, trabajador.Puesto, trabajador.FechaNacimiento, null, null, null, fecha, null, null, null, null);

    private EjecucionPurgaService CrearEjecucion(CaeManagerDbContext contexto) => new(
        contexto, contexto, contexto, contexto, contexto, contexto, contexto,
        new SolicitudPurgaRepository(contexto),
        new ExtraccionIaCacheRepository(contexto),
        new AlmacenamientoArchivosFalso(),
        new TenantActualAmbiental { TenantId = _tenant },
        contexto,
        new TransaccionDeComando(contexto),
        new EnmascaradoAuditoriaTrabajadorAnonimizado(contexto),
        new AlertaOperativaFalsa(),
        Microsoft.Extensions.Options.Options.Create(new RetencionDatosOptions { Activa = true, AniosRetencionTrabajadores = 5 }), NullLogger<EjecucionPurgaService>.Instance);

    private CaeManagerDbContext CrearContexto(
        bool tenantEnLaSesion = true, bool comoRuntime = false, SaveChangesInterceptor? interceptorGuardado = null)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var cadena = comoRuntime ? BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadenaConexion) : _cadenaConexion;
        var builder = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadena, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual));
        if (tenantEnLaSesion) builder.AddInterceptors(new TenantEnLaSesion(_tenant));
        if (interceptorGuardado is not null) builder.AddInterceptors(interceptorGuardado);
        var options = builder.Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class AntesDeGuardar(Func<CancellationToken, Task> accion) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await accion(cancellationToken);
            return result;
        }
    }

    /// <summary>
    /// El Tenant del contexto RLS firmado en cada conexión, como hace <c>TenantRlsConnectionInterceptor</c>
    /// en producción: la ejecución de una purga de Trabajadores llama a
    /// <c>app_enmascarar_auditoria_de_trabajador_anonimizado</c>, que sin Tenant en la
    /// sesión falla con 42501. Cuando la purga se prueba bajo runtime, el contexto firmado
    /// también determina qué filas puede ver y modificar.
    /// </summary>
    private sealed class TenantEnLaSesion(Guid tenant) : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(
            DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await ContextoRlsDePruebas.FijarAsync((NpgsqlConnection)connection, tenantId: tenant);
        }
    }

    private sealed class AlmacenamientoArchivosFalso(bool fallaAlEliminar = false) : IFileStorageService
    {
        public Task<string> GuardarAsync(Stream contenido, string nombreArchivoOriginal, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Stream> AbrirAsync(string identificador, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task EliminarAsync(string identificador, CancellationToken cancellationToken = default) =>
            fallaAlEliminar
                ? throw new IOException("El almacenamiento no está disponible.")
                : Task.CompletedTask;
    }

    private sealed class AlertaOperativaFalsa : IAlertaOperativa
    {
        public List<(string Mensaje, NivelAlertaOperativa Nivel)> Alertas { get; } = [];

        public void Emitir(string mensaje, NivelAlertaOperativa nivel) => Alertas.Add((mensaje, nivel));

        public void CapturarExcepcion(Exception excepcion) { }

        public void DejarMigaDePan(string mensaje) { }

        public IDisposable IniciarAmbitoDeCaptura() => new AmbitoVacio();

        private sealed class AmbitoVacio : IDisposable
        {
            public void Dispose() { }
        }
    }
}
