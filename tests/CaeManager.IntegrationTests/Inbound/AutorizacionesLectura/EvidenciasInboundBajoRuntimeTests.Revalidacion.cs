using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Migrations.PostgreSQL.Migrations;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Theory]
    [InlineData(AccionRevalidacionInbound.Validar)]
    [InlineData(AccionRevalidacionInbound.Confirmar)]
    public async Task El_nivel_exige_el_numero_visto_y_espera_la_correccion_del_Trabajador(AccionRevalidacionInbound accion)
    {
        var solicitud = await AbrirRevalidacionAsync();
        var fila = (await EnColaAsync(solicitud))!;
        var orden = new DecidirRevalidacionInboundCommand(fila.ContratoAccesoId, fila.DocumentoOrigenId,
            fila.Revalidaciones.Single(), AccionRevalidacionInbound.Validar)
        { IdentidadVista = new(fila.Identificador) };
        if (accion == AccionRevalidacionInbound.Confirmar)
        {
            var decision = await Ejecutar(orden);
            decision.EsExitoso.Should().BeTrue();
            orden = orden with { Accion = accion, DecisionId = decision.Valor };
            await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        }

        (await Ejecutar(orden with { IdentidadVista = null })).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await Ejecutar(orden with { IdentidadVista = new("X1234567L") })).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        await using var cambio = await tec.Database.BeginTransactionAsync();
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        ana.CorregirDocumentoIdentidad("X1234567L");
        await tec.SaveChangesAsync();
        var pendiente = Ejecutar(orden);
        var espero = await EsperaAlBloqueanteAsync(Pid(tec), pendiente);
        await cambio.CommitAsync();
        (await pendiente).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        espero.Should().BeTrue();

        await using var control = AbrirContexto();
        var decisiones = await control.Set<DecisionRevalidacionInbound>().AsNoTracking()
            .Where(d => d.RevalidacionId == solicitud.Id).ToListAsync();
        if (orden.DecisionId is { } id)
            decisiones.Should().ContainSingle().Which.Should().Match<DecisionRevalidacionInbound>(
                d => d.Id == id && d.Estado == EstadoVeredictoInbound.EnVentana);
        else
            decisiones.Should().BeEmpty();

        (await Ejecutar(orden with { IdentidadVista = new("x-123.4567 l") })).EsExitoso.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revalidacion_revocada_mientras_espera_el_bloqueo_no_persiste_el_cambio(bool deshacer)
    {
        var s = await AbrirRevalidacionAsync();
        var nivel = (await EnColaAsync(s))!.Revalidaciones.Single();
        var validar = new DecidirRevalidacionInboundCommand(s.ContratoAccesoId, s.DocumentoOrigenId, nivel, AccionRevalidacionInbound.Validar)
        { IdentidadVista = new("12345678Z") };
        await using var primero = Contexto(_lector.Id, _usuarioLector);
        await using var tx = await primero.Database.BeginTransactionAsync();
        if (deshacer)
        {
            var decision = (await Ejecutar(validar)).Valor;
            validar = validar with { Accion = AccionRevalidacionInbound.Deshacer, DecisionId = decision };
            await primero.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM public."DecisionesRevalidacionInbound" WHERE "Id" = {decision} FOR UPDATE""");
        }
        else
            (await new RevalidacionInboundRepository(primero).BloquearAjustesAsync(s.ContratoAccesoId, default)).Should().BeTrue();
        var cartera = new CarteraMemoizada(_cliente);
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var servicio = new DecidirRevalidacionInboundCommandHandler(new AutorizacionInboundQuePermite(), db, cartera,
            Usuario(), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector)),
            new RevalidacionInboundRepository(db), db, db, db, new LectorDocumentosInboundEnBase(db),
            new CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound(
                new CaeManager.Infrastructure.FileStorage.LecturaDeDiscoDelTenantPropietario(Almacen(_lector.Id))),
            SerializarFechas(db), db, db, TimeProvider.System, new TransaccionDeComando(db));
        var pendiente = servicio.Handle(validar, default);
        var espera = await EsperaAlBloqueanteAsync(Pid(primero), pendiente);
        cartera.Revocar();
        await tx.CommitAsync();
        var resultado = await pendiente;
        espera.Should().BeTrue();
        resultado.EsFallido.Should().BeTrue();
        if (deshacer)
            (await primero.Set<DecisionRevalidacionInbound>().AsNoTracking().SingleAsync(d => d.Id == validar.DecisionId))
                .Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        else
            (await EnColaAsync(s))!.Revalidaciones.Should().ContainSingle();
    }

    private async Task<DocumentoPendienteInboundDto?> EnColaAsync(RevalidacionRequisitoInbound solicitud)
    {
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var cola = new ObtenerColaValidacionInboundQueryHandler(db, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(db),
            db, db, db, db, db, new AutorizacionInboundQuePermite(), db);
        return (await cola.Handle(new(), default)).SingleOrDefault(d =>
            d.ContratoAccesoId == solicitud.ContratoAccesoId && d.DocumentoOrigenId == solicitud.DocumentoOrigenId);
    }

    [Fact]
    public async Task RevalidacionB23_la_cola_muestra_el_nivel_del_contrato_y_recupera_el_original_al_deshacer()
    {
        var s = await AbrirRevalidacionAsync();
        var fila = await EnColaAsync(s);
        fila.Should().NotBeNull();
        fila!.GrupoElegible.Should().BeNull();
        fila.NuevaVersionEnRevision.Should().BeFalse();
        var nivel = fila.Revalidaciones.Should().ContainSingle().Which;
        nivel.RevalidacionId.Should().Be(s.Id);
        nivel.RevisionId.Should().Be(s.RevisionId);
        nivel.VersionEvidencia.Should().Be(s.VersionEvidencia);
        nivel.Vigencias.Should().ContainSingle().Which.Meses.Should().Be(10);

        await using var db = Contexto(_lector.Id, _usuarioLector);
        var solicitud = await db.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var decision = solicitud.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        await db.SaveChangesAsync();
        (await EnColaAsync(s)).Should().BeNull();
        decision.Deshacer(_usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        (await EnColaAsync(s))!.Revalidaciones.Should().ContainSingle().Which.RevalidacionId.Should().Be(s.Id);
    }

    [Fact]
    public async Task RevalidacionB23_un_original_con_dos_capas_solo_aparece_una_vez_y_cada_ventana_es_independiente()
    {
        var s = await AbrirRevalidacionAsync();
        await using var db = Contexto(_lector.Id, _usuarioLector);
        var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == s.TipoDocumentoId);
        var plantilla = PlantillaRequisitos.ParaExigenciasDe(_contrato.ClienteEmpresarialId);
        var atributos = new AtributosRequisito(
            OrigenRequisito.ExigenciaN3, ModoVigenciaRequisito.Fija, 12, null, false, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        var requisito = plantilla.AnadirRequisito(tipo, null, atributos);
        db.PlantillasRequisitos.Add(plantilla);
        await db.SaveChangesAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            plantilla.EditarRequisitoTambienParaExistentes(requisito.Id, tipo, null, atributos with { VigenciaMeses = 6 });
            await db.SaveChangesAsync();
            var evidencia = await db.EvidenciasInbound.SingleAsync(e => e.Id == s.EvidenciaId);
            var participacion = await db.Set<ParticipacionContratoAcceso>().SingleAsync(p => p.Id == s.ParticipacionId);
            db.Add(RevalidacionRequisitoInbound.Solicitar(requisito.Id, plantilla.Version,
                participacion, evidencia, tipo, _usuarioLector, DateTime.UtcNow));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        var fila = await EnColaAsync(s);
        fila!.Revalidaciones.Select(n => n.RequisitoId).Should().BeEquivalentTo([s.RequisitoId, requisito.Id]);
        var primera = await db.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync(x => x.Id == s.Id);
        primera.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        await db.SaveChangesAsync();
        (await EnColaAsync(s))!.Revalidaciones.Should().ContainSingle().Which.RequisitoId.Should().Be(requisito.Id);
    }

    private async Task<Result<Guid>> Ejecutar(DecidirRevalidacionInboundCommand orden, ActorAuditoria? actor = null, bool relevo = false)
    {
        var id = relevo ? _relevoLector : _usuarioLector;
        await using var db = Contexto(_lector.Id, id);
        var servicio = new DecidirRevalidacionInboundCommandHandler(new AutorizacionInboundQuePermite(), db, Alcance(),
            relevo ? Relevo() : Usuario(), new ActorAuditoriaFijoFalso(actor ?? ActorAuditoria.Normal(id)),
            new RevalidacionInboundRepository(db), db, db, db, new LectorDocumentosInboundEnBase(db),
            new CaeManager.Infrastructure.Inbound.FileStorage.AdaptadorAlmacenOriginalesInbound(
                new CaeManager.Infrastructure.FileStorage.LecturaDeDiscoDelTenantPropietario(Almacen(_lector.Id))),
            SerializarFechas(db), db, db, TimeProvider.System, new TransaccionDeComando(db));
        return await servicio.Handle(orden, default);
    }

    /// <summary>La baja del Centro no admite una decisión nueva, y la anterior se confirma o se deshace (RecepcionDelCentro).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Revalidacion_con_el_Centro_de_baja_solo_termina_la_decision_anterior(bool deshacer)
    {
        var s = await AbrirRevalidacionAsync();
        var nivel = (await EnColaAsync(s))!.Revalidaciones.Single();
        var validar = new DecidirRevalidacionInboundCommand(s.ContratoAccesoId, s.DocumentoOrigenId, nivel, AccionRevalidacionInbound.Validar)
        { IdentidadVista = new("12345678Z") };
        await CambiarCentroAsync(centro => centro.MarcarComoEliminado(_usuarioLector));

        (await EnColaAsync(s)).Should().BeNull();
        (await Ejecutar(validar)).EsFallido.Should().BeTrue();

        await CambiarCentroAsync(centro => centro.Restaurar());
        var decision = await Ejecutar(validar);
        decision.EsExitoso.Should().BeTrue();
        await CambiarCentroAsync(centro => centro.MarcarComoEliminado(_usuarioLector));
        if (!deshacer)
            await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));

        (await Ejecutar(validar with
        {
            Accion = deshacer ? AccionRevalidacionInbound.Deshacer : AccionRevalidacionInbound.Confirmar,
            DecisionId = decision.Valor
        })).EsExitoso.Should().BeTrue();

        await using var db = Contexto(_lector.Id, _usuarioLector);
        (await db.Set<DecisionRevalidacionInbound>().AsNoTracking().SingleAsync(d => d.Id == decision.Valor)).Estado
            .Should().Be(deshacer ? EstadoVeredictoInbound.Deshecho : EstadoVeredictoInbound.Materializado);
    }

    private async Task CambiarCentroAsync(Action<Domain.Centros.Centro> cambio)
    {
        await using var datos = Contexto(_lector.Id);
        cambio(await datos.Centros.IgnoreQueryFilters().SingleAsync(c => c.Id == _contrato.CentroId));
        await datos.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RevalidacionB23_reingreso_conserva_el_bloqueo_y_solo_recupera_pendientes(bool intento, bool rechazo)
    {
        var s = await AbrirRevalidacionAsync();
        var inicial = (await EnColaAsync(s))!.Revalidaciones.Single();
        var validar = new DecidirRevalidacionInboundCommand(_contrato.Id, _formacion, inicial, AccionRevalidacionInbound.Validar)
        { IdentidadVista = new("12345678Z") };
        if (intento)
        {
            var orden = rechazo ? validar with
            {
                Accion = AccionRevalidacionInbound.Rechazar,
                Rechazo = new(CausaRechazoEvidenciaInbound.Incompleto, "Falta el anexo de formación.")
            } : validar;
            var decision = await Ejecutar(orden);
            decision.EsExitoso.Should().BeTrue();
            if (rechazo)
            {
                await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
                (await Ejecutar(validar with { Accion = AccionRevalidacionInbound.Confirmar, DecisionId = decision.Valor }))
                    .EsExitoso.Should().BeTrue();
            }
        }

        await using var db = Contexto(_lector.Id, _usuarioLector);
        var contrato = await db.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id);
        var otra = CaeManager.Domain.Empresas.Empresa.CrearComoContraparte("Segunda Empresa contratista", "B10380228");
        db.Empresas.Add(otra);
        contrato.AnadirParticipacion(otra.Id, _hoy.AddDays(-6));
        await db.SaveChangesAsync();
        contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-3), _usuarioLector, DateTime.UtcNow.AddDays(-3));
        await db.SaveChangesAsync();
        (await EnColaAsync(s)).Should().BeNull();
        var nueva = contrato.AnadirParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-2),
            TratamientoRequisitosReingreso.Conservar, _usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        var recuperar = validar with
        {
            Accion = AccionRevalidacionInbound.RecuperarPendiente,
            NivelVisto = inicial with { RecuperarEnParticipacionId = nueva.Id }
        };
        (await Ejecutar(validar)).EsFallido.Should().BeTrue();
        var fila = await EnColaAsync(s);
        if (rechazo)
        {
            fila.Should().BeNull();
            (await Ejecutar(recuperar)).EsFallido.Should().BeTrue();
            (await db.Set<RevalidacionRequisitoInbound>().CountAsync()).Should().Be(1);
            return;
        }
        var heredada = fila!.Revalidaciones.Should().ContainSingle().Which;
        heredada.RecuperarEnParticipacionId.Should().Be(nueva.Id);
        (await Ejecutar(validar with { NivelVisto = heredada })).EsFallido.Should().BeTrue();
        var respuestas = await Task.WhenAll(Ejecutar(recuperar), Ejecutar(recuperar, relevo: true));
        var creada = respuestas.Single(r => r.EsExitoso).Valor;
        creada.Should().NotBe(s.Id);
        (await db.Set<RevalidacionRequisitoInbound>().CountAsync()).Should().Be(2);
        var vigente = (await EnColaAsync(s))!.Revalidaciones.Should().ContainSingle().Which;
        vigente.RevalidacionId.Should().Be(creada);
        vigente.RecuperarEnParticipacionId.Should().BeNull();
        var intentoNuevo = await Ejecutar(validar with { NivelVisto = vigente });
        intentoNuevo.EsExitoso.Should().BeTrue();
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        (await Ejecutar(validar with
        {
            NivelVisto = vigente,
            Accion = AccionRevalidacionInbound.Confirmar,
            DecisionId = intentoNuevo.Valor
        })).EsExitoso.Should().BeTrue();
        contrato.RetirarParticipacion(contrato.EmpresaContratistaId, _hoy.AddDays(-1), _usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        var ultima = contrato.AnadirParticipacion(contrato.EmpresaContratistaId, _hoy,
            TratamientoRequisitosReingreso.Conservar, _usuarioLector, DateTime.UtcNow);
        await db.SaveChangesAsync();
        (await EnColaAsync(s)).Should().BeNull();
        var requisito = (await db.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.Requisitos.Any(r => r.Id == s.RequisitoId))).Requisitos.Single(r => r.Id == s.RequisitoId);
        var evidencia = await db.EvidenciasInbound.SingleAsync(e => e.Id == s.EvidenciaId);
        var cobertura = await CoberturasRevalidacionInbound.LeerAsync(db, [requisito], [_contrato.Id], default);
        cobertura!.Restriccion(requisito.Id, evidencia, ultima.Id).Should().Be(RestriccionCobertura.Ninguna);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var veredictos = await new LectorVeredictosTecEnBase(tec).VeredictosAsync();
        var nivel = veredictos.Single(v => v.DocumentoOrigenId == _formacion && v.ContratoAccesoId == _contrato.Id)
            .Revisiones.Should().ContainSingle().Which;
        nivel.Conservada.Should().BeTrue();
        nivel.Estado.Should().Be(EstadoRevisionNivelTec.Validada);
    }

    [Fact]
    public async Task RevalidacionB23_la_correccion_del_Tec_retira_de_la_cola_el_original_y_conserva_su_historial()
    {
        var s = await AbrirRevalidacionAsync();
        var nivel = (await EnColaAsync(s))!.Revalidaciones.Single();
        var accionAnterior = new DecidirRevalidacionInboundCommand(_contrato.Id, _formacion, nivel, AccionRevalidacionInbound.Validar)
        { IdentidadVista = new("12345678Z") };
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var anterior = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
        var ruta = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream("%PDF corregido"u8.ToArray()), "corregido.pdf");
        var nuevo = Documento.DeTrabajador(_ana, anterior.TipoDocumentoId, _hoy,
            VigenciaDocumento.VenceEl(_hoy.AddYears(1)), ruta);
        tec.Documentos.Add(nuevo);
        await tec.SaveChangesAsync();
        anterior.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        (await Ejecutar(accionAnterior)).EsFallido.Should().BeTrue();
        await using var tce = Contexto(_lector.Id, _usuarioLector);
        var cola = new ObtenerColaValidacionInboundQueryHandler(tce, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(tce),
            tce, tce, tce, tce, tce, new AutorizacionInboundQuePermite(), tce);
        var filas = await cola.Handle(new(), default);
        filas.Should().NotContain(f => f.DocumentoOrigenId == _formacion);
        var pendiente = filas.Single(f => f.DocumentoOrigenId == nuevo.Id);
        pendiente.Revalidaciones.Should().BeEmpty();
        pendiente.NuevaVersionEnRevision.Should().BeTrue();
        (await tce.Set<DecisionRevalidacionInbound>().AnyAsync()).Should().BeFalse();
        var evidencia = await tce.EvidenciasInbound.SingleAsync(e => e.Id == s.EvidenciaId);
        evidencia.Version.Should().Be(s.VersionEvidencia);
        var requisito = await tce.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == s.RequisitoId);
        var cobertura = await CoberturasRevalidacionInbound.LeerAsync(tce, [requisito], [_contrato.Id], default);
        cobertura!.Restriccion(requisito.Id, evidencia, s.ParticipacionId).Should().Be(RestriccionCobertura.Pendiente);

        await using var registro = Contexto(_lector.Id, _usuarioLector);
        var aceptada = await CrearRegistro(registro, registro).Handle(new(_contrato.Id, nuevo.Id, _tipoFormacionX, null,
            new(nuevo.FechaEmision, nuevo.FechaVencimiento), HuellaVista: Huella("%PDF corregido"u8.ToArray()))
        { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, nuevo.Id, Huella("%PDF corregido"u8.ToArray())) }, default);
        aceptada.EsExitoso.Should().BeTrue();
        (await tce.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == aceptada.Valor))
            .EvidenciaAnteriorId.Should().Be(s.EvidenciaId);
    }

    [Fact]
    public async Task RevalidacionB23_un_archivo_sustituido_con_fechas_intactas_no_admite_veredicto()
    {
        var s = await AbrirRevalidacionAsync();
        var nivel = (await EnColaAsync(s))!.Revalidaciones.Single();
        var orden = new DecidirRevalidacionInboundCommand(_contrato.Id, _formacion, nivel, AccionRevalidacionInbound.Validar)
        { IdentidadVista = new("12345678Z") };
        var firmado = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream("%PDF firmado"u8.ToArray()), "firmado.pdf");
        await using var origen = Contexto(_contratista.Id, _usuarioContratista);
        var original = await origen.Documentos.SingleAsync(d => d.Id == _formacion);
        original.AdjuntarArchivo(firmado);
        await Assert.ThrowsAsync<DocumentoValidadoException>(() => origen.SaveChangesAsync());
        (await origen.Documentos.AsNoTracking().SingleAsync(d => d.Id == _formacion)).ArchivoUrl.Should().Be(_referenciaOriginal);
        // El cotejo de huella sigue detectando un cambio de contenido en el almacén, sin editar el registro.
        await File.WriteAllBytesAsync(Path.Combine(_rutaArchivos, _referenciaOriginal), "%PDF distinto"u8.ToArray());
        (await Ejecutar(orden)).Error.Should().Be(VeredictoInboundErrores.OriginalCambiado);
        await using var db = Contexto(_lector.Id, _usuarioLector);
        (await db.Set<DecisionRevalidacionInbound>().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RevalidacionB23_decision_manual_recomprueba_el_nivel_deshace_y_confirma_sin_reescribir_la_evidencia(
        bool sustituir, bool ajustar)
    {
        var s = await AbrirRevalidacionAsync();
        var nivel = (await EnColaAsync(s))!.Revalidaciones.Single();
        var validar = new DecidirRevalidacionInboundCommand(s.ContratoAccesoId, s.DocumentoOrigenId, nivel, AccionRevalidacionInbound.Validar)
        { IdentidadVista = new("12345678Z") };

        async Task<IReadOnlyList<DecisionRevalidacionPendienteDto>> Recuperar(Guid centroId)
        {
            await using var db = Contexto(_lector.Id, _relevoLector);
            var consulta = new ObtenerDecisionesRevalidacionQueryHandler(new AutorizacionInboundQuePermite(), db, Alcance(),
                Relevo(), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_relevoLector)), db, db, db,
                new LectorDocumentosInboundEnBase(db), TimeProvider.System, new InvalidadorAlcanceInerte());
            return await consulta.Handle(new(centroId), default);
        }

        (await Ejecutar(validar, ActorAuditoria.SinResolver)).Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        (await Ejecutar(validar with { NivelVisto = nivel with { ToleranciaDias = 90 } })).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        var primera = await Ejecutar(validar);
        primera.EsExitoso.Should().BeTrue();
        var confirmar = validar with { Accion = AccionRevalidacionInbound.Confirmar, DecisionId = primera.Valor };
        (await Ejecutar(confirmar)).Error.Should().Be(VeredictoInboundErrores.EnPlazo);
        (await Ejecutar(confirmar with { Accion = AccionRevalidacionInbound.Deshacer }, relevo: true))
            .Error.Should().Be(VeredictoInboundErrores.NoEncontrado);
        (await Ejecutar(confirmar with { Accion = AccionRevalidacionInbound.Deshacer })).EsExitoso.Should().BeTrue();
        var segunda = await Ejecutar(validar with
        {
            Accion = AccionRevalidacionInbound.Rechazar,
            Rechazo = new(CausaRechazoEvidenciaInbound.Incompleto, "Falta anexo")
        });
        segunda.EsExitoso.Should().BeTrue();
        (await Ejecutar(confirmar)).EsFallido.Should().BeTrue();
        await Task.Delay(VeredictoInbound.VentanaDeshacer + TimeSpan.FromSeconds(1));
        var descartar = confirmar with { Accion = AccionRevalidacionInbound.DescartarObsoleta, DecisionId = segunda.Valor };
        (await Ejecutar(descartar)).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
        (await Recuperar(Guid.NewGuid())).Should().BeEmpty();
        if (ajustar)
        {
            await using var db = Contexto(_lector.Id, _usuarioLector);
            await using var tx = await db.Database.BeginTransactionAsync();
            (await new ContratoAccesoRepository(db).ObtenerBloqueandoCierreAsync(s.ContratoAccesoId)).Should().NotBeNull();
            var requisito = await db.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == s.RequisitoId);
            var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == s.TipoDocumentoId);
            db.Add(AjusteRequisitoContrato.Modificar(s.ContratoAccesoId, requisito, tipo,
                new(ModoVigenciaRequisito.Fija, 7, null, null), "Cambio del contrato", _usuarioLector, _hoy, null, _hoy));
            await db.SaveChangesAsync();
            var concurrente = Ejecutar(confirmar with { DecisionId = segunda.Valor }, relevo: true);
            bool espero;
            try
            {
                espero = await EsperaAlBloqueanteAsync(Pid(db), concurrente);
            }
            finally
            {
                await tx.CommitAsync();
            }
            (await concurrente).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
            espero.Should().BeTrue();
        }
        var pendiente = (await Recuperar(_contrato.CentroId)).Should().ContainSingle().Which;
        pendiente.DecisionId.Should().Be(segunda.Valor);
        pendiente.PuedeDeshacer.Should().BeFalse();
        pendiente.PuedeConfirmar.Should().Be(!ajustar);
        pendiente.NivelCambiado.Should().Be(ajustar);
        var retomar = confirmar with { DecisionId = pendiente.DecisionId, NivelVisto = pendiente.Nivel };
        if (ajustar)
        {
            (await Ejecutar(retomar, relevo: true)).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
            (await Ejecutar(retomar with { Accion = AccionRevalidacionInbound.DescartarObsoleta }, relevo: true))
                .EsExitoso.Should().BeTrue();
            (await EnColaAsync(s))!.Revalidaciones.Single().Vigencias.Single().Meses.Should().Be(7);
            return;
        }
        if (sustituir)
        {
            await using var db = Contexto(_lector.Id, _usuarioLector);
            var plantilla = await db.PlantillasRequisitos.Include(p => p.Requisitos)
                .SingleAsync(p => p.Requisitos.Any(r => r.Id == s.RequisitoId));
            var tipo = await db.TiposDocumento.SingleAsync(t => t.Id == s.TipoDocumentoId);
            plantilla.EditarRequisitoTambienParaExistentes(s.RequisitoId, tipo, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 8, null, false, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            await db.SaveChangesAsync();
            (await Ejecutar(confirmar with { DecisionId = segunda.Valor })).Error.Should().Be(VeredictoInboundErrores.NoAplicable);
            var retirada = (await Recuperar(_contrato.CentroId)).Should().ContainSingle().Which;
            retirada.Tipo.Should().BeNull();
            retirada.Nivel.Should().BeNull();
            (await Ejecutar(descartar with { NivelVisto = null, RevalidacionObsoletaId = retirada.RevalidacionId },
                relevo: true)).EsExitoso.Should().BeTrue();
            (await db.Set<DecisionRevalidacionInbound>().SingleAsync(d => d.Id == segunda.Valor)).Estado
                .Should().Be(EstadoVeredictoInbound.Descartado);
            return;
        }
        (await Ejecutar(retomar, relevo: true)).EsExitoso.Should().BeTrue();
        (await Recuperar(_contrato.CentroId)).Should().BeEmpty();
        (await CoberturaDeAsync(s)).Should().Be(RestriccionCobertura.Rechazada);
        var actividad = await ActividadAsync();
        actividad.RevalidacionesPorNivel.Should().Be(new DecisionesConfirmadasTce(0, 1, 0));
        actividad.Manuales.Total.Should().Be(0);
        (await EnColaAsync(s)).Should().BeNull();
        await using var control = Contexto(_lector.Id, _usuarioLector);
        var original = await control.EvidenciasInbound.SingleAsync(e => e.Id == s.EvidenciaId);
        original.Version.Should().Be(s.VersionEvidencia);
        original.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, false, false, true)]
    [InlineData(false, false, false, false, true, true)]
    public async Task RevalidacionB23_edicion_general_confirma_los_originales_o_revierte_los_dos_guardados(
        bool equivalente, bool exencion, bool enVentana, bool vencidoRenovable, bool sustituido = false, bool cadena = false)
    {
        var evidencia = enVentana ? Guid.Empty : await RegistrarAsync(_formacion, _tipoFormacionX);
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        var atributos = new AtributosRequisito(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12,
            null, false, null, DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        await using (var alta = Contexto(_lector.Id, _usuarioLector))
        {
            await PedidosDelCentroDePrueba.RetirarAsync(alta, _contrato.CentroId);
            var tipo = await alta.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
            var pedido = equivalente
                ? new TipoDocumento("Formación de acceso", null, false, 4, AmbitoAplicacion.Trabajador,
                    sensibilidad: SensibilidadDocumental.DatosPersonales)
                : tipo;
            if (equivalente)
                alta.TiposDocumento.Add(pedido);
            var requisito = plantilla.AnadirRequisito(pedido, null, atributos);
            alta.PlantillasRequisitos.Add(plantilla);
            if (equivalente)
                alta.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(tipo, requisito));
            await alta.SaveChangesAsync();
        }

        await using var db = Contexto(_lector.Id, _usuarioLector);
        var tenant = new TenantActualAmbiental { TenantId = _lector.Id };
        // La confirmación exige el mismo día de Madrid que la vista previa.
        var reloj = new RelojDePrueba.RelojActualizable();
        using var servicios = new ServiceCollection()
            .AddSingleton<MediatR.IRequestHandler<LineaInboundVigenteQuery, bool>>(
                new LineaInboundVigenteQueryHandler(db, tenant, reloj)).BuildServiceProvider();
        var mediador = new MediatR.Mediator(servicios);
        var permisos = new AutorizacionInboundQuePermite();
        var invalidador = new InvalidadorAlcanceInerte();
        var actor = new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_usuarioLector));
        var lector = new LectorDocumentosInboundEnBase(db);
        var previa = new ObtenerPreviaEdicionGeneralQueryHandler(db, db, db, db, Alcance(), permisos, mediador,
            reloj, invalidador, Usuario(), actor, tenant, db, db, lector);
        var consulta = new ObtenerPreviaEdicionGeneralQuery(plantilla.Id, plantilla.Requisitos.Single().Id,
            plantilla.Version, atributos with { VigenciaMeses = 8, Criterio = "Revisar el programa" });
        var sinCartera = new ObtenerPreviaEdicionGeneralQueryHandler(db, db, db, db,
            new AlcanceDatosServiceFalso(clienteIds: []), permisos, mediador, reloj,
            invalidador, Usuario(), actor, tenant, db, db, lector);
        (await sinCartera.Handle(consulta, default)).Should().BeNull();
        if (sustituido)
        {
            await using var tec = Contexto(_contratista.Id, _usuarioContratista);
            var viejo = await tec.Documentos.SingleAsync(d => d.Id == _formacion);
            var aceptadas = new List<Guid> { evidencia };
            if (cadena)
            {
                var pdf = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream("%PDF intermedio"u8.ToArray()), "intermedio.pdf");
                var intermedio = Documento.DeTrabajador(_ana, viejo.TipoDocumentoId, _hoy.AddMonths(-1), VigenciaDocumento.NoCaduca, pdf);
                tec.Documentos.Add(intermedio);
                await tec.SaveChangesAsync();
                viejo.SustituirPor(intermedio, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
                await tec.SaveChangesAsync();
                aceptadas.Add(await RegistrarAsync(intermedio.Id, _tipoFormacionX, huella: Huella("%PDF intermedio"u8.ToArray())));
                viejo = intermedio;
            }
            var ruta = await Almacen(_contratista.Id).GuardarAsync(new MemoryStream("%PDF corregido"u8.ToArray()), "corregido.pdf");
            var nuevo = Documento.DeTrabajador(_ana, viejo.TipoDocumentoId, _hoy, VigenciaDocumento.VenceEl(_hoy.AddYears(1)), ruta);
            tec.Documentos.Add(nuevo);
            await tec.SaveChangesAsync();
            viejo.SustituirPor(nuevo, MotivoSustitucionDocumento.Renovacion, DateTime.UtcNow);
            await tec.SaveChangesAsync();
            // La evidencia intermedia se acaba de validar. El corte debe incluirla también.
            reloj.Actualizar();
            var conSustitucion = await previa.Handle(consulta, default);
            conSustitucion.Should().NotBeNull();
            conSustitucion!.OriginalesEnContratos.Should().Be(aceptadas.Count);
            await HabilitarRevalidacionAisladaAsync();
            (await Crear(db).Handle(new AplicarEdicionGeneralCommand(consulta, conSustitucion!), default)).EsExitoso.Should().BeTrue();
            var reservas = await db.Set<RevalidacionRequisitoInbound>().AsNoTracking().ToListAsync();
            reservas.Select(r => r.EvidenciaId).Should().BeEquivalentTo(aceptadas);
            var reserva = reservas.Single(r => r.EvidenciaId == evidencia);
            await using var contexto = Contexto(_lector.Id, _usuarioLector);
            var editado = await contexto.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == reserva.RequisitoId);
            var anterior = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == evidencia);
            var coberturas = await CoberturasRevalidacionInbound.LeerAsync(contexto, [editado], [_contrato.Id], default);
            coberturas!.Restriccion(editado.Id, anterior, reserva.ParticipacionId).Should().Be(RestriccionCobertura.Pendiente);
            return;
        }
        if (vencidoRenovable)
        {
            var antes = await previa.Handle(consulta, default);
            antes!.OriginalesEnContratos.Should().Be(1);
            await using var cambio = Contexto(_lector.Id);
            await cambio.ContratosAcceso.Where(c => c.Id == _contrato.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.FechaFin, _hoy.AddDays(-1)));
            var renovable = await cambio.ContratosAcceso.SingleAsync(c => c.Id == _contrato.Id);
            renovable.Renovar(_hoy.AddMonths(1), _usuarioLector, DateTime.UtcNow);
            (await previa.Handle(consulta, default)).Should().BeNull("el original sigue siendo reutilizable tras renovar");
            (await Crear(db).Handle(new AplicarEdicionGeneralCommand(consulta, antes), default)).EsFallido.Should().BeTrue();
            return;
        }
        if (enVentana)
        {
            var anterior = await previa.Handle(consulta, default);
            anterior.Should().NotBeNull();
            anterior!.OriginalesEnContratos.Should().Be(0);
            await HabilitarRevalidacionAisladaAsync();
            await using var paralelo = AbrirContexto();
            var veredicto = await RegistroPrevio(paralelo, Alcance()).Handle(
                new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal) { IdentidadVista = new("12345678Z"), Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal) }, default);
            veredicto.EsExitoso.Should().BeTrue();
            (await previa.Handle(consulta, default)).Should().BeNull();
            (await Crear(db).Handle(new AplicarEdicionGeneralCommand(consulta, anterior), default)).EsFallido.Should().BeTrue();
            (await db.Set<RevalidacionRequisitoInbound>().CountAsync()).Should().Be(0);
            return;
        }
        var impacto = await previa.Handle(consulta, default);
        impacto.Should().NotBeNull();
        impacto!.OriginalesEnContratos.Should().Be(1);
        impacto.Contratos.Should().BePositive();
        db.ChangeTracker.Entries().Should().BeEmpty();
        var orden = new AplicarEdicionGeneralCommand(consulta, impacto);
        AplicarEdicionGeneralCommandHandler Crear(IUnitOfWork unidad, AlcanceDatosServiceFalso? cartera = null,
            bool compatibles = true) =>
            new(db, db, db, db, cartera ?? Alcance(), permisos, mediador, reloj, invalidador, Usuario(), actor,
                tenant, db, db, lector, new PlantillaRequisitosRepository(db), new RevalidacionInboundRepository(db),
                SerializarFechas(db), new TransaccionDeComando(db, invalidador), unidad, new(compatibles));
        (await Crear(db, compatibles: false).Handle(orden, default)).Error.Codigo.Should().Be("Requisitos.RelevoEnCurso");
        (await Crear(db).Handle(orden, default)).EsFallido.Should().BeTrue("todavía no se ha concedido escritura");
        await HabilitarRevalidacionAisladaAsync();
        if (exencion)
        {
            await using var cambio = Contexto(_lector.Id, _usuarioLector);
            var tipo = new TipoDocumento("Respaldo de excepción", null, false, 5, AmbitoAplicacion.Empresa);
            cambio.TiposDocumento.Add(tipo);
            var respaldo = Documento.DeEmpresa(_cliente, tipo.Id, _hoy, VigenciaDocumento.NoCaduca, "respaldo.pdf");
            cambio.Documentos.Add(respaldo);
            await cambio.SaveChangesAsync();
            cambio.ExcepcionesRequisito.Add(ExcepcionRequisito.Marcar(_contrato.Id, plantilla.Requisitos.Single(),
                _ana, "Visita temporal", "Ana Ruiz", "Dirección de PRL", respaldo.Id, _usuarioLector,
                _hoy, _hoy.AddDays(1), _hoy));
            await cambio.SaveChangesAsync();
            (await ActividadAsync()).MarcasNoAplica.Should().Be(1);
            (await previa.Handle(consulta, default)).Should().BeNull();
            (await Crear(db).Handle(orden, default)).EsFallido.Should().BeTrue();
            (await db.Set<RevalidacionRequisitoInbound>().CountAsync()).Should().Be(0);
            return;
        }
        var distinta = consulta with { Atributos = consulta.Atributos with { VigenciaMeses = 7 } };
        (await Crear(db).Handle(orden with { Edicion = distinta }, default)).EsFallido.Should().BeTrue();
        var intentos = 0;
        var fallo = Crear(new UnidadDeTrabajoDePrueba(async ct =>
        {
            var filas = await db.SaveChangesAsync(ct);
            if (++intentos == 2)
                throw new InvalidOperationException("Fallo tras abrir la revalidación");
            return filas;
        }));
        await FluentActions.Awaiting(() => fallo.Handle(orden, default)).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Fallo tras abrir la revalidación");
        (await db.Set<RevalidacionRequisitoInbound>().CountAsync()).Should().Be(0);
        (await previa.Handle(consulta, default)).Should().Be(impacto);
        var centros = new List<Guid> { _contrato.CentroId };
        var retiro = Crear(new UnidadDeTrabajoDePrueba(async ct =>
        {
            var filas = await db.SaveChangesAsync(ct);
            if (await db.Set<RevalidacionRequisitoInbound>().AnyAsync(ct))
                centros.Clear();
            return filas;
        }), new AlcanceDatosServiceFalso(clienteIds: [_cliente], centroIdsParaGestion: centros));
        (await retiro.Handle(orden, default)).EsFallido.Should().BeTrue();
        centros.Should().BeEmpty();
        (await db.Set<RevalidacionRequisitoInbound>().CountAsync()).Should().Be(0);
        (await previa.Handle(consulta, default)).Should().Be(impacto);
        (await Crear(db).Handle(orden, default)).EsExitoso.Should().BeTrue();
        (await Crear(db).Handle(orden, default)).EsFallido.Should().BeTrue();
        var solicitud = await db.Set<RevalidacionRequisitoInbound>().AsNoTracking().SingleAsync();
        solicitud.EvidenciaId.Should().Be(evidencia);
        solicitud.TipoDocumentoId.Should().Be(_tipoFormacionX);
        var nivel = (await EnColaAsync(solicitud))!.Revalidaciones.Should().ContainSingle().Which;
        nivel.Vigencias.Single().Meses.Should().Be(8);
        nivel.Criterio.Should().Be("Revisar el programa");
        nivel.RevisionId.Should().Be(solicitud.RevisionId);
    }

    private async Task HabilitarRevalidacionAisladaAsync()
    {
        // El permiso de escritura solo se ensaya en la base aislada hasta conectar la revisión efectiva y D-12.
        await using var propietaria = new NpgsqlConnection(_cadena);
        await propietaria.OpenAsync();
        await using var permisos = new NpgsqlCommand("""
            SELECT count(*) FROM pg_catalog.pg_class c
            WHERE c.oid IN ('public."RevalidacionesRequisitoInbound"'::regclass, 'public."DecisionesRevalidacionInbound"'::regclass)
              AND c.relrowsecurity AND c.relforcerowsecurity
              AND has_table_privilege('cae_app_runtime', c.oid, 'SELECT')
              AND NOT has_any_column_privilege('cae_app_runtime', c.oid, 'INSERT,UPDATE')
              AND NOT has_any_column_privilege('cae_app_soporte', c.oid, 'SELECT,INSERT,UPDATE')
              AND NOT has_table_privilege('cae_app_runtime', c.oid, 'DELETE,TRUNCATE')
            """, propietaria);
        (await permisos.ExecuteScalarAsync()).Should().Be(2L);
        await using var habilitar = new NpgsqlCommand("""
            GRANT INSERT ON TABLE public."RevalidacionesRequisitoInbound" TO cae_app_runtime;
            GRANT INSERT, UPDATE ("Estado", "CerradaPorUsuarioId", "CerradaEnUtc")
                ON TABLE public."DecisionesRevalidacionInbound" TO cae_app_runtime;
            """, propietaria);
        await habilitar.ExecuteNonQueryAsync();
    }

    private async Task<RevalidacionRequisitoInbound> AbrirRevalidacionAsync(bool porEquivalencia = false)
    {
        await HabilitarRevalidacionAisladaAsync();
        var evidenciaId = await RegistrarAsync(_formacion, _tipoFormacionX);
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        await PedidosDelCentroDePrueba.RetirarAsync(contexto, _contrato.CentroId);
        var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
        var plantilla = PlantillaRequisitos.ParaCentro(_contrato.CentroId);
        var atributos = new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 12, null, false, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        // Por equivalencia, el nivel pide otro tipo y acepta el del original.
        var pedido = tipo;
        if (porEquivalencia)
        {
            pedido = new TipoDocumento("Formación homologada del puesto", null, false, 30, tipo.AmbitoAplicacion,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            contexto.TiposDocumento.Add(pedido);
            await contexto.SaveChangesAsync();
        }
        var requisito = plantilla.AnadirRequisito(pedido, null, atributos);
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();
        if (porEquivalencia)
            contexto.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(tipo, requisito));
        plantilla.EditarRequisitoParaAltasPosteriores(requisito.Id, pedido, null, atributos with { VigenciaMeses = 11 });
        await contexto.SaveChangesAsync();
        await using var tx = await contexto.Database.BeginTransactionAsync();
        plantilla.EditarRequisitoTambienParaExistentes(requisito.Id, pedido, null, atributos with { VigenciaMeses = 10 });
        await contexto.SaveChangesAsync();
        requisito.VersionTambienExistentes.Should().Be(plantilla.Version);
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == evidenciaId);
        var participacion = await contexto.Set<ParticipacionContratoAcceso>().SingleAsync(p => p.ContratoAccesoId == _contrato.Id);
        var solicitud = RevalidacionRequisitoInbound.Solicitar(requisito.Id, plantilla.Version,
            participacion, evidencia, tipo, _usuarioLector, DateTime.UtcNow);
        contexto.Add(solicitud);
        await contexto.SaveChangesAsync();
        await tx.CommitAsync();
        plantilla.EditarRequisitoParaAltasPosteriores(requisito.Id, pedido, null, atributos with { VigenciaMeses = 9 });
        await contexto.SaveChangesAsync();
        return solicitud;
    }

    [Theory]
    [InlineData(EstadoRevisionNivelTec.Pendiente)]
    [InlineData(EstadoRevisionNivelTec.Validada)]
    [InlineData(EstadoRevisionNivelTec.Rechazada)]
    [InlineData(EstadoRevisionNivelTec.Incompleta)]
    public async Task RevalidacionB23_el_Tenant_TEC_recibe_con_su_nivel_la_revision_de_un_original_equivalente(EstadoRevisionNivelTec estado)
    {
        var s = await AbrirRevalidacionAsync(porEquivalencia: true);
        if (estado != EstadoRevisionNivelTec.Pendiente)
        {
            await using var contexto = Contexto(_lector.Id, _usuarioLector);
            var solicitud = await contexto.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
            var decision = estado == EstadoRevisionNivelTec.Validada
                ? solicitud.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado)
                : solicitud.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Rechazado,
                    estado == EstadoRevisionNivelTec.Incompleta ? CausaRechazoEvidenciaInbound.Incompleto : CausaRechazoEvidenciaInbound.Ilegible,
                    "Falta un anexo");
            await contexto.SaveChangesAsync();
            var espera = decision.EfectivoDesdeUtc - DateTime.UtcNow;
            if (espera > TimeSpan.Zero)
                await Task.Delay(espera + TimeSpan.FromMilliseconds(50));
            solicitud.Materializar(decision.Id, LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var lector = new LectorVeredictosTecEnBase(tec);
        var enlace = (await lector.VeredictosConEnlacesAsync()).Single(v =>
            v.Veredicto.DocumentoOrigenId == s.DocumentoOrigenId && v.Veredicto.ContratoAccesoId == s.ContratoAccesoId);
        var veredicto = enlace.Veredicto;
        enlace.RequisitosPorEquivalencia.Should().Equal(s.RequisitoId);
        enlace.EquivalenciaReservada.Should().BeFalse();
        var nivel = veredicto.Revisiones.Should().ContainSingle().Which;
        nivel.RequisitoId.Should().Be(s.RequisitoId);
        nivel.Estado.Should().Be(estado);
        nivel.Conservada.Should().BeFalse();
        (await lector.VeredictosAsync()).Single(v => v.DocumentoOrigenId == s.DocumentoOrigenId
            && v.ContratoAccesoId == s.ContratoAccesoId).Revisiones.Should().BeNullOrEmpty("control: la lectura anterior no la da");
    }

    private RevalidacionRequisitoInbound.Lectura LecturaRevalidacion(RevalidacionRequisitoInbound s) =>
        new(s.Id, s.RevisionId, s.VersionEvidencia, new(s.ContratoAccesoId, s.TenantOrigenId, s.DocumentoOrigenId,
            s.HuellaSha256, s.TipoDocumentoId, s.FechaEmision, s.FechaVencimiento), _usuarioLector, false, new string('b', 64));

    private async Task<RestriccionCobertura> CoberturaDeAsync(RevalidacionRequisitoInbound solicitud)
    {
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var requisito = await contexto.Set<RequisitoPlantilla>().SingleAsync(r => r.Id == solicitud.RequisitoId);
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.Id == solicitud.EvidenciaId);
        requisito.VersionTambienExistentes.Should().Be(solicitud.RevisionId);
        requisito.HistorialEdiciones.Revisiones.Select(r => r.TambienExistentes).Should().Equal(false, true, false);
        requisito.HistorialEdiciones.Revisiones[1].RevisionAplicadaId.Should().Be(solicitud.RevisionId);
        requisito.HistorialEdiciones.ParaContrato(requisito, _contrato.OrdenAltaRequisitos).VigenciaMeses.Should().Be(10);
        requisito.VigenciaMeses.Should().Be(9);
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var meses = await tec.Database.SqlQuery<int>($"""
            SELECT "VigenciaMeses" AS "Value" FROM public.app_inbound_tec_requerimientos()
            WHERE "ContratoAccesoId" = {_contrato.Id} AND "RequisitoId" = {requisito.Id}
            """).SingleAsync();
        meses.Should().Be(10);
        var coberturas = await CoberturasRevalidacionInbound.LeerAsync(contexto, [requisito], [_contrato.Id], CancellationToken.None);
        var cobertura = coberturas!.Restriccion(requisito.Id, evidencia, solicitud.ParticipacionId);
        var veredictos = await new LectorVeredictosTecEnBase(tec).VeredictosAsync();
        var nivel = veredictos.Single(v => v.DocumentoOrigenId == solicitud.DocumentoOrigenId
            && v.ContratoAccesoId == solicitud.ContratoAccesoId).Revisiones.Should().ContainSingle().Which;
        nivel.RequisitoId.Should().Be(requisito.Id);
        nivel.Conservada.Should().BeFalse();
        nivel.Estado.Should().Be(cobertura switch
        {
            RestriccionCobertura.Pendiente => EstadoRevisionNivelTec.Pendiente,
            RestriccionCobertura.Rechazada => EstadoRevisionNivelTec.Incompleta,
            RestriccionCobertura.Ninguna => EstadoRevisionNivelTec.Validada,
            _ => throw new InvalidOperationException("Se esperaba una revisión vigente.")
        });
        await using var ajeno = Contexto(_otro.Id, _usuarioOtro);
        (await new LectorVeredictosTecEnBase(ajeno).VeredictosAsync())
            .Should().NotContain(v => v.DocumentoOrigenId == solicitud.DocumentoOrigenId);
        return cobertura;
    }

    [Fact]
    public async Task RevalidacionB23_un_cambio_general_posterior_invalida_la_lectura_y_protege_el_historial()
    {
        var s = await AbrirRevalidacionAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var solicitud = await contexto.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var plantilla = await contexto.PlantillasRequisitos.Include(p => p.Requisitos)
            .SingleAsync(p => p.Requisitos.Any(r => r.Id == s.RequisitoId));
        var tipo = await contexto.TiposDocumento.SingleAsync(t => t.Id == _tipoFormacionX);
        var vigente = new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.Fija, 9, null, false, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);
        plantilla.EditarRequisitoTambienParaExistentes(s.RequisitoId, tipo, null, vigente).Should().BeTrue();
        await contexto.SaveChangesAsync();
        var requisito = plantilla.Requisitos.Single();
        requisito.VersionTambienExistentes.Should().NotBe(s.RevisionId);
        (await EnColaAsync(s)).Should().BeNull();
        requisito.HistorialEdiciones.ParaContrato(requisito, _contrato.OrdenAltaRequisitos).VigenciaMeses.Should().Be(9);
        plantilla.EditarRequisitoTambienParaExistentes(s.RequisitoId, tipo, null, vigente).Should().BeFalse();
        solicitud.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        var obsoleta = await FluentActions.Awaiting(() => contexto.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        obsoleta.Which.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        obsoleta.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("TR_Revalidacion_Revision");

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var tx = await conexion.BeginTransactionAsync();
        var sql = new EdicionGeneralRequisitoInbound().DownOperations.OfType<SqlOperation>().First().Sql;
        await using var revertir = new NpgsqlCommand(sql, conexion, tx);
        var error = await FluentActions.Awaiting(() => revertir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task RevalidacionB23_solo_una_decision_concurrente_y_se_conserva_el_intento_deshecho()
    {
        var s = await AbrirRevalidacionAsync();
        await using var primero = Contexto(_lector.Id, _usuarioLector);
        await using var segundo = Contexto(_lector.Id, _usuarioLector);
        var a = await primero.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var b = await segundo.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var lectura = LecturaRevalidacion(s);
        var decision = a.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        b.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Rechazado,
            CausaRechazoEvidenciaInbound.Incompleto, "Falta anexo");
        await using var tx = await primero.Database.BeginTransactionAsync();
        await primero.SaveChangesAsync();
        var pendiente = segundo.SaveChangesAsync();
        bool espero;
        try
        {
            espero = await EsperaAlBloqueanteAsync(Pid(primero), pendiente);
        }
        finally
        {
            await tx.CommitAsync();
        }
        var error = await FluentActions.Awaiting(() => pendiente).Should().ThrowAsync<DbUpdateException>();
        error.Which.InnerException.Should().BeOfType<PostgresException>().Which.ConstraintName.Should().Be("IX_DecisionRevalidacion_Unica");
        espero.Should().BeTrue();
        decision.Deshacer(_usuarioLector, DateTime.UtcNow);
        await primero.SaveChangesAsync();
        a.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Rechazado,
            CausaRechazoEvidenciaInbound.Incompleto, "Falta anexo");
        await primero.SaveChangesAsync();

        await using var control = Contexto(_lector.Id, _usuarioLector);
        var historial = (await control.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync()).Decisiones;
        historial.Should().HaveCount(2);
        historial.Single(d => d.Id == decision.Id).Estado.Should().Be(EstadoVeredictoInbound.Deshecho);
        historial.Single(d => d.Id != decision.Id).CausaRechazo.Should().Be(CausaRechazoEvidenciaInbound.Incompleto);
        (await CoberturaDeAsync(s)).Should().Be(RestriccionCobertura.Pendiente);
        (await control.EvidenciasInbound.SingleAsync()).Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        await using var ajeno = Contexto(_contratista.Id, _usuarioContratista);
        (await ajeno.Set<RevalidacionRequisitoInbound>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.Set<DecisionRevalidacionInbound>().IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task RevalidacionB23_un_nuevo_intento_espera_el_cierre_y_recibe_la_ventana_completa()
    {
        var s = await AbrirRevalidacionAsync();
        await using var primero = Contexto(_lector.Id, _usuarioLector);
        await using var segundo = Contexto(_lector.Id, _usuarioLector);
        var a = await primero.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var b = await segundo.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var lectura = LecturaRevalidacion(s);
        var decision = a.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        await primero.SaveChangesAsync();
        var antiguo = b.Decidir(lectura, _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Rechazado,
            CausaRechazoEvidenciaInbound.Ilegible, "Texto borroso");
        await using var tx = await primero.Database.BeginTransactionAsync();
        decision.Deshacer(_usuarioLector, DateTime.UtcNow);
        await primero.SaveChangesAsync();
        var pendiente = segundo.SaveChangesAsync();
        DateTime antesDeConfirmar;
        try
        {
            (await EsperaAlBloqueanteAsync(Pid(primero), pendiente)).Should().BeTrue();
            antesDeConfirmar = DateTime.UtcNow;
        }
        finally
        {
            await tx.CommitAsync();
        }
        await pendiente;
        antiguo.RegistradoEnUtc.Should().BeOnOrAfter(antesDeConfirmar.AddMicroseconds(-1));
        antiguo.RegistradoEnUtc.Should().BeOnOrAfter(decision.CerradaEnUtc!.Value);
        antiguo.EfectivoDesdeUtc.Should().Be(antiguo.RegistradoEnUtc + VeredictoInbound.VentanaDeshacer);
    }

    [Fact]
    public async Task RevalidacionB23_protege_el_original_la_ventana_y_la_reversion()
    {
        var s = await AbrirRevalidacionAsync();
        await using var contexto = Contexto(_lector.Id, _usuarioLector);
        var solicitud = await contexto.Set<RevalidacionRequisitoInbound>().Include(x => x.Decisiones).SingleAsync();
        var decision = solicitud.Decidir(LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow, TipoVeredictoInbound.Validado);
        await contexto.SaveChangesAsync();
        var precoz = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE public."DecisionesRevalidacionInbound"
               SET "Estado" = 'Materializado', "CerradaPorUsuarioId" = {_usuarioLector}, "CerradaEnUtc" = "EfectivoDesdeUtc" + interval '1 second'
             WHERE "Id" = {decision.Id}
            """)).Should().ThrowAsync<PostgresException>();
        precoz.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        var cambio = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE public."RevalidacionesRequisitoInbound" SET "HuellaSha256" = repeat('0',64) WHERE "Id" = {s.Id}"""))
            .Should().ThrowAsync<PostgresException>();
        cambio.Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);

        var espera = decision.EfectivoDesdeUtc - DateTime.UtcNow;
        if (espera > TimeSpan.Zero)
            await Task.Delay(espera + TimeSpan.FromMilliseconds(50));
        solicitud.Materializar(decision.Id, LecturaRevalidacion(s), _usuarioLector, DateTime.UtcNow);
        await contexto.SaveChangesAsync();
        contexto.ChangeTracker.Clear();
        var firme = await contexto.Set<DecisionRevalidacionInbound>().SingleAsync();
        firme.Estado.Should().Be(EstadoVeredictoInbound.Materializado);
        firme.CerradaPorUsuarioId.Should().Be(_usuarioLector);
        (await CoberturaDeAsync(s)).Should().Be(RestriccionCobertura.Ninguna);
        var reabrir = await FluentActions.Awaiting(() => contexto.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE public."DecisionesRevalidacionInbound"
               SET "Estado" = 'Descartado', "CerradaEnUtc" = clock_timestamp()
             WHERE "Id" = {decision.Id}
            """)).Should().ThrowAsync<PostgresException>();
        reabrir.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);

        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        await using var tx = await conexion.BeginTransactionAsync();
        await tx.SaveAsync("antes_de_revertir_nivel");
        var sqlNivel = new HuellaNivelRevalidacionInbound().DownOperations.OfType<SqlOperation>().First().Sql;
        await using var revertirNivel = new NpgsqlCommand(sqlNivel, conexion, tx);
        var falloNivel = await FluentActions.Awaiting(() => revertirNivel.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        falloNivel.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync("antes_de_revertir_nivel");
        await tx.SaveAsync("antes_de_revertir_tec");
        var sqlTec = new VeredictosTecPorNivel().DownOperations.OfType<SqlOperation>().First().Sql;
        await using var revertirTec = new NpgsqlCommand(sqlTec, conexion, tx);
        var falloTec = await FluentActions.Awaiting(() => revertirTec.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        falloTec.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync("antes_de_revertir_tec");
        var sql = new RevalidacionPorRequisitoInbound().DownOperations.OfType<SqlOperation>().Single().Sql;
        await using var revertir = new NpgsqlCommand(sql, conexion, tx);
        var error = await FluentActions.Awaiting(() => revertir.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await tx.RollbackAsync();
    }
}
