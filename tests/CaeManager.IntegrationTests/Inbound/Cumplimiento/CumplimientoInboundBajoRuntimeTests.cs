using System.Text.Json;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.AltaAutonoma;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Inbound;
using CaeManager.Infrastructure.Inbound.Cumplimiento;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace CaeManager.IntegrationTests.Inbound.Cumplimiento;

public sealed class CumplimientoInboundBajoRuntimeTests
{
    [Fact]
    public async Task Expediente_de_inspeccion_distingue_dia_observado_y_omite_salud_y_datos_sin_trazabilidad()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de inspección");
        var tec = new Tenant("Tenant TEC de inspección");
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var propietario = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, hoy, reloj);
        var despacho = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despacho.DespacharTenantAsync(tce.Id, default);
        var id = Guid.NewGuid();
        var traza = new RegistroDelExpediente();
        var puerta = new PuertaExpediente();
        var handler = new PrepararExpedienteInspeccionInboundQueryHandler(puerta,
            new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), db, db, db, db, db,
            new CurrentUserServiceFalso(id, tenantOrigenId: tce.Id), new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(id)),
            new TenantActualAmbiental { TenantId = tce.Id }, traza, reloj);
        var pregunta = new PrepararExpedienteInspeccionInboundQuery(contrato.Id, contrato.Participaciones.Single().Id, null, hoy);
        var salud = await db.EvidenciasInbound.SingleAsync(e => e.TipoDocumentoId == tipos[3].Id);

        (await handler.Handle(pregunta, default)).Should().BeNull("el Actor Sistema de la siembra no exporta");
        sistema.Dispose();
        (await handler.Handle(pregunta with { Fecha = hoy.AddDays(1) }, default)).Should().BeNull();
        (await handler.Handle(pregunta with { TrabajadorOrigenId = salud.TrabajadorOrigenId }, default)).Should().BeNull();
        (await handler.Handle(pregunta with { ParticipacionId = Guid.NewGuid() }, default)).Should().BeNull();
        traza.Registros.Should().BeEmpty();

        var copia = await handler.Handle(pregunta, default);
        copia.Should().NotBeNull();
        copia!.VeredictosMaterializados.Should().BeEmpty("las evidencias de la siembra no tienen un veredicto B-22 enlazado");
        copia.EstadosObservados.Should().HaveCount(4).And.OnlyContain(f => f.ObservadoDesde == hoy);
        var json = System.Text.Encoding.UTF8.GetString(copia.ExportarJson());
        json.Should().NotContain(tipos[3].Id.ToString()).And.NotContain("12345678Z").And.NotContain("copia.pdf");
        traza.Registros.Should().ContainSingle().Which["finalidad"].Should().Be("expediente-inspeccion-inbound");

        reloj.FijarDia(hoy.AddDays(3));
        using (AmbitoActorAuditoria.EstablecerSistema())
            await PublicarPasadaAsync(arnes, despacho, tce.Id, hoy.AddDays(3));
        (await handler.Handle(pregunta, default))!.EstadosObservados.Should().Equal(copia.EstadosObservados);
        var actual = await handler.Handle(pregunta with { Fecha = hoy.AddDays(3) }, default);
        actual!.EstadosObservados.Single(e => e.TipoDocumentoId == tipos[0].Id).ObservadoDesde.Should().Be(hoy.AddDays(3));

        traza.TrasRegistrar = () => puerta.Permite = false;
        (await handler.Handle(pregunta, default)).Should().BeNull("la autorización se vuelve a comprobar tras registrar la exportación");
    }

    private sealed class PuertaExpediente : CaeManager.Application.Inbound.Autorizacion.IAutorizacionInbound
    {
        public bool Permite { get; set; } = true;
        public Task<bool> TieneAsync(CaeManager.Application.Inbound.Autorizacion.CapacidadInbound capacidad,
            CancellationToken cancellationToken) => Task.FromResult(Permite);
    }

    private sealed class RegistroDelExpediente : IRegistroExportacionService
    {
        public List<IReadOnlyDictionary<string, string>> Registros { get; } = [];
        public Action? TrasRegistrar { get; set; }
        public Task RegistrarAsync(string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default)
        {
            Registros.Add(criterios);
            TrasRegistrar?.Invoke();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task El_despacho_materializa_el_valorador_con_historial_RLS_y_minimo_de_datos_de_salud()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de cumplimiento");
        var otroTce = new Tenant("Otro Tenant TCE");
        var tec = new Tenant("Tenant TEC de cumplimiento");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, otroTce, tec);

        using var ambitoTenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, hoy, reloj);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(5, "hay cuatro veredictos y el aviso de alta");

        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var filas = await contexto.EstadosCumplimientoInbound.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        filas.Should().HaveCount(5, "sin registrar el suscriptor, el despacho deja la proyección vacía");
        filas.Should().OnlyContain(f => f.TenantId == tce.Id && f.ParticipacionId == contrato.Participaciones.Single().Id);
        var alcance = new AlcanceDatosServiceFalso();
        var alVuelo = (await ValoracionCumplimientoInbound.ValorarCentroAsync(contexto, contexto, contexto, contexto,
            alcance, contrato.CentroId, hoy, (ids, _) => Task.FromResult(ids), CancellationToken.None)).Single().Requisitos;
        alVuelo.Should().HaveCount(5);
        foreach (var requisito in alVuelo)
        {
            var fila = filas.Single(f => f.TipoDocumentoId == requisito.TipoDocumentoId
                && f.TrabajadorOrigenId == (requisito.TrabajadorOrigenId ?? Guid.Empty));
            fila.Estado.Should().Be(requisito.Valorado.Resultado.Estado.ToString());
            if (!requisito.Valorado.RevelaSalud)
                (fila.Causa, fila.Vencimiento).Should().Be((requisito.Valorado.Resultado.Causa?.ToString(), requisito.Valorado.Resultado.Vencimiento));
        }

        var salud = filas.Single(f => f.TipoDocumentoId == tipos[3].Id);
        filas.Single(f => f.TipoDocumentoId == tipos[1].Id).Causa.Should().Be(nameof(CausaNoAptitudInbound.Vencido));
        filas.Single(f => f.TipoDocumentoId == tipos[2].Id).Causa.Should().Be(nameof(CausaNoAptitudInbound.SinDocumentoValidado));
        (salud.Estado, salud.Causa, salud.Vencimiento).Should().Be((nameof(EstadoAptitudInbound.Apto), (string?)null, (DateOnly?)null));
        (await contexto.CambiosCumplimientoInbound.AnyAsync(c => c.EstadoCumplimientoId == salud.Id)).Should().BeFalse();
        (await contexto.RegistrosAuditoria.AnyAsync(r => r.EntidadTipo == nameof(EvidenciaInbound))).Should().BeTrue();
        (await contexto.RegistrosAuditoria.AnyAsync(r => r.EntidadTipo == nameof(EstadoCumplimientoInbound)
            || r.EntidadTipo == nameof(CambioCumplimientoInbound))).Should().BeFalse();
        foreach (var entidad in new[] { typeof(EstadoCumplimientoInbound), typeof(CambioCumplimientoInbound) })
            contexto.Model.FindEntityType(entidad)!.GetProperties().Where(p => p.ClrType == typeof(string) || p.ClrType == typeof(byte[]))
                .Select(p => p.Name).Should().BeEquivalentTo(new[] { "Estado", "Causa" });

        var participacionId = contrato.Participaciones.Single().Id;
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, participacionId, null, tipos[0].Id, hoy);
        var consultaSalud = consulta with { TipoDocumentoId = salud.TipoDocumentoId, TrabajadorOrigenId = salud.TrabajadorOrigenId };
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, alcance, new AutorizacionInboundQuePermite(), reloj);
        (await handler.Handle(consultaSalud, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));

        // La primera pasada tras vencer se procesa en D+3; la transición se observa en D+3.
        var diaDePasada = hoy.AddDays(3);
        reloj.FijarDia(diaDePasada);
        await PublicarPasadaAsync(arnes, despachador, tce.Id, diaDePasada);
        (await handler.Handle(consultaSalud, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
        (await handler.Handle(consulta with { Fecha = hoy.AddDays(1) }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
        (await handler.Handle(consulta with { Fecha = diaDePasada }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, hoy));
        var consultaTolerancia = consulta with { TipoDocumentoId = tipos[4].Id, Fecha = diaDePasada };
        (await handler.Handle(consultaTolerancia, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.EnTolerancia, null, hoy));
        (await contexto.CambiosCumplimientoInbound.IgnoreQueryFilters().CountAsync()).Should().Be(6);

        var fueraDeCartera = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(clienteIds: []),
            new AutorizacionInboundQuePermite(), reloj);
        (await fueraDeCartera.Handle(consulta, CancellationToken.None)).Should().BeNull();

        var diaDeDespacho = diaDePasada.AddDays(1);
        reloj.FijarInstante(DiaDeNegocio.InicioEnUtc(diaDeDespacho).AddMinutes(-1));
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.TipoDocumentoId == tipos[0].Id);
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Otro, "Falta una página.", Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        // Simula la causa ya almacenada por B-22b. Para el cumplimiento sigue siendo una evidencia Rechazada.
        contexto.Entry(evidencia).Property(e => e.CausaRechazo).CurrentValue = CausaRechazoEvidenciaInbound.Incompleto;
        await new EvidenciaInboundRepository(contexto, reloj).RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        await contexto.Entry(evidencia).ReloadAsync();
        (evidencia.Estado, evidencia.CausaRechazo).Should().Be((EstadoEvidenciaInbound.Rechazada, CausaRechazoEvidenciaInbound.Incompleto));

        reloj.FijarInstante(DiaDeNegocio.InicioEnUtc(diaDeDespacho));
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        (await handler.Handle(consulta with { Fecha = diaDeDespacho }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinDocumentoValidado, null));
        (await handler.Handle(consulta with { Fecha = diaDePasada }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, hoy));
        (await handler.Handle(consulta with { Fecha = diaDePasada.AddDays(-1) }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));

        evidencia.Validar(Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        var relojDelEventoAtrasado = new Reloj(hoy);
        await new EvidenciaInboundRepository(contexto, relojDelEventoAtrasado).RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        var seguro = filas.Single(e => e.TipoDocumentoId == tipos[0].Id);
        var ultimoCambio = await contexto.CambiosCumplimientoInbound.Where(c => c.EstadoCumplimientoId == seguro.Id)
            .OrderByDescending(c => c.Revision).FirstAsync();
        ultimoCambio.FechaEfecto.Should().Be(diaDeDespacho, "la revalidación conserva su fecha aunque el reloj de la bandeja sea anterior");
        ultimoCambio.Causa.Should().Be(nameof(CausaNoAptitudInbound.Vencido));

        var segundaPasada = hoy.AddDays(7);
        reloj.FijarDia(segundaPasada);
        await PublicarPasadaAsync(arnes, despachador, tce.Id, segundaPasada);
        (await handler.Handle(consultaTolerancia with { Fecha = hoy.AddDays(4) }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.EnTolerancia, null, hoy));
        (await handler.Handle(consultaTolerancia with { Fecha = hoy.AddDays(5) }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.EnTolerancia, null, hoy));
        (await handler.Handle(consultaTolerancia with { Fecha = segundaPasada }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, hoy));

        using var ambitoAjeno = AmbitoTenantExplicito.Establecer(otroTce.Id);
        using var serviciosAjenos = arnes.Servicios.CreateScope();
        var ajeno = serviciosAjenos.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await ajeno.VigenciasCumplimientoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.EstadosCumplimientoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.CambiosCumplimientoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Archivar_el_tipo_equivalente_cambia_la_siguiente_valoracion_y_conserva_el_dia_cerrado()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de cumplimiento");
        var tec = new Tenant("Tenant TEC de cumplimiento");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, hoy, reloj, conEvidencias: false);
        var poliza = tipos[1];
        var seguro = await contexto.RequisitosPlantilla.SingleAsync(r => r.TipoDocumentoId == tipos[0].Id);
        contexto.EquivalenciasDocumentales.Add(EquivalenciaDocumental.Crear(poliza, seguro));
        var vence = hoy.AddDays(15);
        await new EvidenciaInboundRepository(contexto, reloj).AgregarAsync(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), poliza.Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), hoy, vence, false, null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime), CancellationToken.None);
        await contexto.SaveChangesAsync();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);

        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(
            contrato.Id, contrato.Participaciones.Single().Id, null, seguro.TipoDocumentoId, hoy);
        var acreditado = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, vence);
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(acreditado);

        var siguiente = hoy.AddDays(1);
        reloj.FijarDia(siguiente);
        poliza.Archivar(sustituto: null);
        await contexto.SaveChangesAsync();
        await PublicarPasadaAsync(arnes, despachador, tce.Id, siguiente);

        (await handler.Handle(consulta with { Fecha = siguiente }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinDocumentoValidado, null));
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(acreditado);
    }

    [Theory]
    [InlineData(0, false, ResultadoComprobacionCredencial.Autorizado)]
    [InlineData(-1, false, ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData(0, true, ResultadoComprobacionCredencial.NoAutorizado)]
    public async Task El_carne_contrasta_el_cumplimiento_del_dia_con_otro_contrato_incompleto_y_bloqueo_personal(
        int diasHastaVencer, bool bloqueoPersonal, ResultadoComprobacionCredencial esperado)
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var tce = new Tenant("Tenant TCE de portería");
        var tec = new Tenant("Tenant TEC de portería");
        var usuario = Guid.NewGuid();
        var usuarioTec = Guid.NewGuid();
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, servicios =>
            servicios.AddScoped<ICurrentUserService>(_ => AmbitoTenantExplicito.TenantIdActual == tec.Id
                ? new CurrentUserServiceFalso(usuarioTec, tenantOrigenId: tec.Id)
                : new CurrentUserServiceFalso(usuario, tenantOrigenId: tce.Id)), tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (a, tipos) = await SembrarAsync(db, tec.Id, hoy, reloj, conEvidencias: false);
        var b = ContratoAcceso.Crear(
            a.ClienteEmpresarialId, a.CentroId, a.EmpresaContratistaId, hoy.AddDays(-5), null, null);
        b.VincularTenantContratista(tec.Id);
        db.ContratosAcceso.Add(b);
        await db.SaveChangesAsync();

        // El runtime solo puede leer ProductosContratados. La conexión de siembra deja vigente
        // la línea del Tenant beneficiario antes de ejercitar las asignaciones y la portería.
        var beneficiario = new TenantActualAmbiental { TenantId = tce.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario)
            .AddInterceptors(new TenantSelladoInterceptor(beneficiario)).Options;
        await using (var siembra = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), beneficiario))
        {
            siembra.ProductosContratados.Add(ProductoContratado.Contratar(LineaProductoContratado.Inbound, "cus_PagadorPorteria",
                TramoTrabajadoresActivos.De1A10, ModalidadSuscripcionAlta.Anual, ahora.AddDays(-30), ahora));
            await siembra.SaveChangesAsync();
        }

        Guid trabajador;
        using (AmbitoTenantExplicito.Establecer(tec.Id))
        using (var origen = arnes.Servicios.CreateScope())
        {
            var datos = origen.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            var empresa = new Empresa("Empresa de origen", "B10380194");
            datos.Empresas.Add(empresa);
            await datos.SaveChangesAsync();
            var ficha = Trabajador.DeEmpresa(empresa.Id, "Ana", "Pérez", "12345678Z");
            datos.Trabajadores.Add(ficha);
            datos.ConsentimientosLecturaDocumental.Add(
                ConsentimientoLecturaDocumental.Otorgar(usuarioTec, "v1", ahora));
            datos.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(tce.Id, usuarioTec, ahora));
            await datos.SaveChangesAsync();
            trabajador = ficha.Id;
            foreach (var contrato in new[] { a, b })
                datos.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                    tce.Id, contrato.Id, contrato.CentroId, trabajador, usuarioTec, ahora));
            await datos.SaveChangesAsync();
        }
        var confirmadas = await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(
            arnes.CadenaPropietario, tec.Id);
        confirmadas.Should().Be(2);

        var repositorio = new EvidenciaInboundRepository(db, reloj);
        foreach (var tipo in tipos)
            await AcreditarAsync(a, tipo, tipo == tipos[0] ? hoy.AddDays(diasHastaVencer) : hoy,
                ConclusionAptitud.Apto);
        await AcreditarAsync(b, tipos[3], hoy, bloqueoPersonal ? ConclusionAptitud.NoApto : ConclusionAptitud.Apto);
        var carne = CredencialAcceso.Emitir(new CredencialAcceso.Sujeto(tec.Id, trabajador, "Ana Pérez", "12345678Z"),
            usuario, ahora, serieAnterior: null);
        db.CredencialesAcceso.Add(carne);
        await db.SaveChangesAsync();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        var filas = await db.EstadosCumplimientoInbound.AsNoTracking().ToListAsync();
        var propias = filas.Where(f => f.ContratoAccesoId == a.Id).ToList();
        propias.Should().HaveCount(tipos.Length);
        propias.Single(f => f.TipoDocumentoId == tipos[0].Id).Estado.Should().Be(diasHastaVencer < 0
            ? nameof(EstadoAptitudInbound.NoApto) : nameof(EstadoAptitudInbound.Apto));
        propias.Single(f => f.TrabajadorOrigenId == trabajador && f.TipoDocumentoId == tipos[3].Id).Estado.Should()
            .Be(bloqueoPersonal ? nameof(EstadoAptitudInbound.NoApto) : nameof(EstadoAptitudInbound.Apto));
        filas.Single(f => f.ContratoAccesoId == b.Id && f.TipoDocumentoId == tipos[0].Id).Estado.Should()
            .Be(nameof(EstadoAptitudInbound.NoApto));

        var directorio = Directory.CreateTempSubdirectory("cumplimiento-carne-");
        try
        {
            var firmante = new FirmanteCredencialAcceso(new LlaveroCredencialAcceso(
                Path.Combine(directorio.FullName, "llavero.json"), new EphemeralDataProtectionProvider(), reloj: reloj),
                Options.Create(new OpcionesFirmaCredencialAcceso()), reloj);
            var porteria = new ComprobadorCredencialEnCentro(firmante, new CredencialAccesoRepository(db),
                new UsuarioControlAccesoCentroRepository(db), db, db, db, db, new AlcanceDatosServiceFalso(),
                ambito.ServiceProvider.GetRequiredService<ICurrentUserService>(), new AutorizacionInboundQuePermite());
            var comprobada = await ComprobarAsync(hoy);
            comprobada.Should().NotBeNull();
            comprobada!.Aptitud.Should().NotBeNull();
            comprobada.Resultado.Should().Be(esperado);
            var completo = propias.All(f => f.Estado == nameof(EstadoAptitudInbound.Apto));
            (comprobada.Resultado == ResultadoComprobacionCredencial.Autorizado).Should().Be(completo);
            comprobada.OtroContratoSinCompletar.Should().Be(completo);
            if (completo)
                comprobada.Aptitud!.Dto.ContratoAccesoId.Should().Be(a.Id);
            (await ComprobarAsync(hoy.AddDays(-1))).Should().BeNull("el cumplimiento no prorroga el carné");

            Task<CredencialComprobada?> ComprobarAsync(DateOnly limite)
            {
                var centro = new CentroConFechaMaxima(a.CentroId, limite);
                var token = firmante.Firmar(new CredencialParaFirmar(carne.Id, carne.Serie, [centro])).Single();
                // Un token ilegible también daría null y ocultaría un fallo en la comprobación de la fecha.
                var verificada = firmante.Verificar(token);
                verificada.Should().NotBeNull();
                verificada!.CredencialId.Should().Be(carne.Id);
                verificada.Serie.Should().Be(carne.Serie);
                verificada.Centros.Should().ContainSingle().Which.Should().Be(centro);
                return porteria.ComprobarAsync(token, a.CentroId, false, hoy, CancellationToken.None);
            }
        }
        finally
        {
            directorio.Delete(recursive: true);
        }

        Task AcreditarAsync(
            ContratoAcceso contrato, TipoDocumento tipo, DateOnly vence, ConclusionAptitud conclusion) =>
            repositorio.AgregarAsync(EvidenciaInbound.Registrar(
                new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
                new EvidenciaInbound.Sujeto(tipo.RevelaSalud ? trabajador : null, "Ana Pérez",
                    tipo.RevelaSalud ? "12345678Z" : null),
                hoy.AddDays(contrato == a ? -4 : -2), vence, tipo.RevelaSalud, tipo.RevelaSalud ? conclusion : null,
                new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
                usuario, ahora),
                CancellationToken.None);
    }

    [Fact]
    public async Task Un_no_apto_de_otro_contrato_del_Centro_invalida_la_proyeccion_como_en_la_valoracion_al_vuelo()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de paridad");
        var tec = new Tenant("Tenant TEC de paridad");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contratoA, tipos) = await SembrarAsync(contexto, tec.Id, hoy, reloj);
        var tipo = tipos[3];
        var aptoA = await contexto.EvidenciasInbound.SingleAsync(e => e.TipoDocumentoId == tipo.Id);
        var trabajador = aptoA.TrabajadorOrigenId!.Value;
        var contratoB = ContratoAcceso.Crear(contratoA.ClienteEmpresarialId, contratoA.CentroId,
            contratoA.EmpresaContratistaId, hoy.AddDays(-5), null, null);
        contratoB.VincularTenantContratista(tec.Id);
        contexto.ContratosAcceso.Add(contratoB);
        await contexto.SaveChangesAsync();

        var repositorio = new EvidenciaInboundRepository(contexto, reloj);
        await repositorio.AgregarAsync(Conclusion(contratoB, ConclusionAptitud.Apto), CancellationToken.None);
        await contexto.SaveChangesAsync();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        (await FilaBAsync()).Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));

        var noAptoA = Conclusion(contratoA, ConclusionAptitud.NoApto);
        await repositorio.AgregarAsync(noAptoA, CancellationToken.None);
        await contexto.SaveChangesAsync();
        var avisos = await contexto.EventosBandejaSalida.AsNoTracking().Where(e => e.Estado == EstadoEventoBandejaSalida.Pendiente)
            .ToListAsync();
        avisos.Select(e => e.AgregadoId).Should().BeEquivalentTo(new[] { contratoA.Id, contratoB.Id });
        foreach (var aviso in avisos)
        {
            aviso.Tipo.Should().Be(RecalcularCumplimientoInbound.TipoPorVeredicto);
            using var datos = JsonDocument.Parse(aviso.Payload);
            datos.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(nameof(RecalcularCumplimientoInbound.ContratoAccesoId));
            datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.ContratoAccesoId)).GetGuid().Should().Be(aviso.AgregadoId);
        }

        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(2);

        var alcance = new AlcanceDatosServiceFalso(clienteIds: [contratoA.ClienteEmpresarialId]);
        var alVuelo = (await ValoracionCumplimientoInbound.ValorarCentroAsync(contexto, contexto, contexto, contexto, alcance,
            contratoA.CentroId, hoy, (ids, _) => Task.FromResult(ids), CancellationToken.None)).Single(c => c.Contrato.Id == contratoB.Id)
            .Requisitos.Single(r => r.TipoDocumentoId == tipo.Id).Valorado.Resultado;
        alVuelo.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        var fila = await FilaBAsync();
        (fila.Estado, fila.Causa, fila.Vencimiento).Should().Be((alVuelo.Estado.ToString(), (string?)null, (DateOnly?)null));
        (await contexto.CambiosCumplimientoInbound.AnyAsync(c => c.EstadoCumplimientoId == fila.Id)).Should().BeFalse();

        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contratoB.Id, fila.ParticipacionId, trabajador, tipo.Id, hoy);
        var autorizacion = new AutorizacionInboundQuePermite();
        var conTenantEntero = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            autorizacion, reloj);
        (await conTenantEntero.Handle(consulta, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, null, null));
        var conCarteraParcial = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, alcance, autorizacion, reloj);
        (await conCarteraParcial.Handle(consulta, CancellationToken.None)).Should().BeNull(
            "la Asignación de Cartera parcial hace visible el contrato, pero no permite leer el No apto materializado a partir de otro contrato");

        await GuionesVueltaInbound.EjecutarAsync(arnes.CadenaPropietario, "04-abrir.sql");
        noAptoA.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Motivo de prueba", Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await repositorio.RegistrarCambioDeVeredictoAsync(noAptoA, CancellationToken.None);
        await contexto.SaveChangesAsync();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(2);
        (await FilaBAsync()).Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto), "sigue bloqueando mientras está en corrección");

        var correccion = Conclusion(contratoA, ConclusionAptitud.Apto);
        typeof(EvidenciaInbound).GetProperty(nameof(EvidenciaInbound.CorrigeEvidenciaId))!.SetValue(correccion, noAptoA.Id);
        await repositorio.AgregarAsync(correccion, CancellationToken.None);
        await contexto.SaveChangesAsync();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(2);
        (await FilaBAsync()).Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));

        Task<EstadoCumplimientoInbound> FilaBAsync() => contexto.EstadosCumplimientoInbound.AsNoTracking()
            .SingleAsync(e => e.ContratoAccesoId == contratoB.Id && e.TipoDocumentoId == tipo.Id && e.TrabajadorOrigenId == trabajador);

        EvidenciaInbound Conclusion(ContratoAcceso contrato, ConclusionAptitud conclusion) => EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
            new EvidenciaInbound.Sujeto(trabajador, "Sujeto de prueba", "12345678Z"), hoy.AddDays(-1), hoy.AddDays(15), true, conclusion, new($"{Guid.NewGuid():N}/apto.pdf", new string('c', 64)), Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task El_alta_el_rechazo_y_la_revalidacion_de_un_tipo_de_salud_con_archivo_solo_publican_referencias()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de avisos de salud");
        var tec = new Tenant("Tenant TEC de avisos de salud");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, hoy, reloj, conEvidencias: false);
        var otro = ContratoAcceso.Crear(contrato.ClienteEmpresarialId, contrato.CentroId,
            contrato.EmpresaContratistaId, hoy, null, null);
        otro.VincularTenantContratista(tec.Id);
        contexto.ContratosAcceso.Add(otro);
        await contexto.SaveChangesAsync();

        var tipo = tipos.Single(t => t.RevelaSalud);
        var usuario = Guid.NewGuid();
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
            new EvidenciaInbound.Sujeto(Guid.NewGuid(), "Sujeto de prueba", "12345678Z"),
            hoy.AddDays(-1), hoy.AddDays(10), soloConclusionAptitud: false, conclusion: null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            usuario, reloj.GetUtcNow().UtcDateTime);
        var repositorio = new EvidenciaInboundRepository(contexto, reloj);
        await repositorio.AgregarAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Motivo de prueba", usuario,
            reloj.GetUtcNow().UtcDateTime.AddMinutes(1));
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        evidencia.Validar(usuario, reloj.GetUtcNow().UtcDateTime.AddMinutes(2));
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();

        var avisos = await contexto.EventosBandejaSalida.AsNoTracking()
            .Where(e => e.Tipo != RecalcularCumplimientoInbound.TipoVigencia).ToListAsync();
        avisos.Where(e => e.AgregadoId == contrato.Id).Should().HaveCount(3);
        avisos.Where(e => e.AgregadoId == otro.Id).Should().HaveCount(3);
        foreach (var aviso in avisos)
        {
            aviso.Tipo.Should().Be(RecalcularCumplimientoInbound.TipoPorVeredicto);
            aviso.VersionEsquema.Should().Be(1);
            using var datos = JsonDocument.Parse(aviso.Payload);
            datos.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(nameof(RecalcularCumplimientoInbound.ContratoAccesoId));
            datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.ContratoAccesoId)).GetGuid().Should().Be(aviso.AgregadoId);
        }
    }

    [Fact]
    public async Task El_veredicto_y_el_cierre_despachados_tras_medianoche_se_fechan_al_procesarlos()
    {
        var diaDeVencimiento = DiaDeNegocio.Hoy();
        var reloj = new Reloj(diaDeVencimiento);
        var tce = new Tenant("Tenant TCE de fechas efectivas");
        var tec = new Tenant("Tenant TEC de fechas efectivas");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, diaDeVencimiento, reloj);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);

        var tipo = tipos[2];
        var vencimiento = diaDeVencimiento.AddDays(30);
        var diaSiguiente = diaDeVencimiento.AddDays(1);
        var medianoche = DiaDeNegocio.InicioEnUtc(diaSiguiente);
        reloj.FijarInstante(medianoche.AddMinutes(-1));
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), diaDeVencimiento.AddDays(-1),
            vencimiento, false, null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await new EvidenciaInboundRepository(contexto, reloj).AgregarAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();

        reloj.FijarInstante(medianoche.AddSeconds(30));
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipo.Id, diaDeVencimiento);
        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, vencimiento);
        (await handler.Handle(consulta, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        (await handler.Handle(consulta with { Fecha = diaSiguiente }, CancellationToken.None)).Should().Be(apto);

        var diaDelEventoDeCierre = diaSiguiente.AddDays(1);
        reloj.FijarDia(diaDelEventoDeCierre);
        contrato.Finalizar(diaSiguiente, diaDelEventoDeCierre);
        var bandejaSalida = ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>();
        bandejaSalida.Registrar(new ContratoAccesoFinalizado(
            contrato.Id, contrato.CentroId, contrato.EmpresaContratistaId, diaSiguiente));
        await contexto.SaveChangesAsync();

        reloj.FijarDia(diaDelEventoDeCierre.AddDays(1));
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        (await handler.Handle(consulta with { Fecha = diaSiguiente }, CancellationToken.None)).Should().Be(apto);
        (await handler.Handle(consulta with { Fecha = diaDelEventoDeCierre }, CancellationToken.None)).Should().Be(apto);
        (await handler.Handle(consulta with { Fecha = diaDelEventoDeCierre.AddDays(1) }, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_vinculo_efectivo_tras_la_pasada_observa_una_sola_vez_el_ultimo_dia_sin_veredictos(
        bool vinculadoAlCrear, bool pendienteDeConfirmar)
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE del vínculo");
        var tec = new Tenant("Tenant TEC del vínculo");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await ambito.ServiceProvider.GetRequiredService<PublicadorCumplimientoInbound>().PublicarAsync(hoy, CancellationToken.None);
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, hoy, reloj, fechaFin: hoy, conEvidencias: false,
            vinculadoAlCrear: vinculadoAlCrear, pendienteDeConfirmar: pendienteDeConfirmar);
        var pendientes = db.EventosBandejaSalida.AsNoTracking().Where(e => e.Estado == EstadoEventoBandejaSalida.Pendiente);
        (await pendientes.SingleAsync()).Tipo.Should().Be(RecalcularCumplimientoInbound.TipoVigencia);
        if (!vinculadoAlCrear || pendienteDeConfirmar)
        {
            (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
            (await db.EstadosCumplimientoInbound.AnyAsync()).Should().BeFalse();
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                if (pendienteDeConfirmar)
                    contrato.ConfirmarPorTenantContratista();
                else
                    contrato.VincularTenantContratista(tec.Id);
                await db.SaveChangesAsync();
                (await pendientes.SingleAsync()).Tipo.Should().Be(RecalcularCumplimientoInbound.TipoEstable);
                (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(0);
                await tx.CommitAsync();
            });
        }

        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        var consulta = new ObtenerCumplimientoInboundAFechaQueryHandler(db, db, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var pregunta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipos[0].Id, hoy);
        reloj.FijarDia(hoy.AddDays(1));
        (await consulta.Handle(pregunta, CancellationToken.None)).Should().Be(
            new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinDocumentoValidado, null));
        (await consulta.Handle(pregunta with { Fecha = hoy.AddDays(-1) }, CancellationToken.None)).Should().BeNull();
    }

    [Theory]
    [InlineData(TratamientoRequisitosReingreso.Conservar)]
    [InlineData(TratamientoRequisitosReingreso.Rechazar)]
    [InlineData(TratamientoRequisitosReingreso.Limpiar)]
    public async Task La_eleccion_solo_afecta_a_la_Participacion_nueva_y_no_al_dia_cerrado(
        TratamientoRequisitosReingreso tratamiento)
    {
        var inicio = DiaDeNegocio.Hoy();
        var reloj = new Reloj(inicio);
        var tce = new Tenant("Tenant TCE de la conservación");
        var tec = new Tenant("Tenant TEC de la conservación");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, inicio, reloj);
        var anterior = contrato.Participaciones.Single();
        var otra = new Empresa("Otra Empresa contratista de prueba", "B10380202");
        db.Empresas.Add(otra);
        var vence = inicio.AddDays(15);
        var validada = reloj.GetUtcNow().UtcDateTime;
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipos[2].Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), inicio, vence, false, null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), Guid.NewGuid(), validada);
        await new EvidenciaInboundRepository(db, reloj).AgregarAsync(evidencia, CancellationToken.None);
        await db.SaveChangesAsync();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        var consulta = new ObtenerCumplimientoInboundAFechaQueryHandler(db, db, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var diaCerrado = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, anterior.Id, null, tipos[0].Id, inicio);
        var original = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, inicio);
        reloj.FijarDia(inicio.AddDays(1));
        (await consulta.Handle(diaCerrado, CancellationToken.None)).Should().Be(original);

        contrato.AnadirParticipacion(otra.Id, inicio);
        contrato.RetirarParticipacionPorId(anterior.Id, inicio.AddDays(1), Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        var alta = inicio.AddDays(2);
        reloj.FijarDia(alta);
        var nueva = contrato.AnadirParticipacion(anterior.EmpresaContratistaId, alta, tratamiento,
            Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);

        var actual = diaCerrado with { ParticipacionId = nueva.Id, Fecha = alta };
        var conserva = tratamiento == TratamientoRequisitosReingreso.Conservar;
        var sinDocumento = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.SinDocumentoValidado, null);
        (await consulta.Handle(actual, CancellationToken.None)).Should().Be(conserva
            ? new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, inicio) : sinDocumento);
        var licencia = actual with { TipoDocumentoId = tipos[2].Id };
        (await consulta.Handle(licencia, CancellationToken.None)).Should().Be(conserva
            ? new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, vence) : sinDocumento);

        reloj.FijarInstante(reloj.GetUtcNow().UtcDateTime.AddHours(1));
        var ahora = reloj.GetUtcNow().UtcDateTime;
        var posterior = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipos[2].Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), alta, vence.AddDays(1), false, null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('b', 64)), Guid.NewGuid(), ahora,
            subidoEnUtc: ahora.AddMinutes(-1));
        await new EvidenciaInboundRepository(db, reloj).AgregarAsync(posterior, CancellationToken.None);
        await db.SaveChangesAsync();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        (await consulta.Handle(licencia, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, vence.AddDays(1)));
        (await consulta.Handle(diaCerrado, CancellationToken.None)).Should().Be(original);
        var guardada = await db.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == evidencia.Id);
        guardada.ValidadaEnUtc.Should().Be(validada);
        guardada.FechaVencimiento.Should().Be(vence);
    }

    [Fact]
    public async Task El_relevo_revisa_la_aceptacion_anterior_a_la_exigencia_aunque_03_ya_publico_el_dia()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy.AddDays(-1));
        var tce = new Tenant("Tenant TCE de la exigencia");
        var tec = new Tenant("Tenant TEC de la Participación");
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, hoy, reloj);
        reloj.FijarDia(hoy);
        var diario03 = $"dia:{hoy.DayNumber}:{contrato.Id:N}";
        ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>()
            .Registrar(new RecalcularCumplimientoInbound(contrato.Id, diario03));
        await db.SaveChangesAsync();
        var despacho = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despacho.DespacharTenantAsync(tce.Id, default);
        var seguro = db.EstadosCumplimientoInbound.AsNoTracking().Where(e => e.TipoDocumentoId == tipos[0].Id);
        (await seguro.SingleAsync()).Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));

        // La misma aceptación ya no sirve al pedir un documento específico para el Centro.
        var plantilla = await db.PlantillasRequisitos.AsTracking().Include(p => p.Requisitos).SingleAsync();
        plantilla.RetirarRequisito(plantilla.Requisitos.Single(r => r.TipoDocumentoId == tipos[0].Id).Id);
        await db.SaveChangesAsync();
        plantilla.AnadirRequisito(tipos[0], null, new AtributosRequisito(OrigenRequisito.PropioTenant,
            ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null, DestinatarioRequisito.Todos,
            TiposContratacion.Todos, [], AmbitoDocumentoRequisito.EspecificoCentro));
        await db.SaveChangesAsync();
        (await despacho.DespacharTenantAsync(tce.Id, default)).Should().Be(0);
        await PublicarPasadaAsync(arnes, despacho, tce.Id, hoy);
        var revisado = await seguro.SingleAsync();
        revisado.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
        revisado.Causa.Should().Be(nameof(CausaNoAptitudInbound.SinDocumentoValidado));

        using var reinicio = arnes.Servicios.CreateScope();
        await reinicio.ServiceProvider.GetRequiredService<PublicadorCumplimientoInbound>().PublicarAsync(hoy, default);
        (await despacho.DespacharTenantAsync(tce.Id, default)).Should().Be(0);
        (await db.EventosBandejaSalida.Where(e => e.Tipo == RecalcularCumplimientoInbound.TipoEstable)
            .Select(e => e.ClaveIdempotencia).ToListAsync()).Should().BeEquivalentTo(
                [diario03, $"dia:exigencia-04:{hoy.DayNumber}:{contrato.Id:N}"]);
    }

    [Theory]
    [InlineData("dia")]
    [InlineData("dia:origen-2")]
    public async Task El_relevo_recalcula_una_vez_el_contrato_con_origen_ajeno_aunque_el_dia_ya_este_publicado(string prefijoAnterior)
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de recálculo");
        var tec = new Tenant("Tenant TEC de la Participación");
        var otro = new Tenant("Tenant TEC de otra Empresa");
        using var sistema = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec, otro);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, hoy, reloj, conEvidencias: false);
        var diario = $"{prefijoAnterior}:{hoy.DayNumber}:{contrato.Id:N}";
        var bandeja = ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>();
        bandeja.Registrar(new RecalcularCumplimientoInbound(contrato.Id, diario));
        var repositorio = new EvidenciaInboundRepository(db, reloj);
        await repositorio.AgregarAsync(EvidenciaInbound.Registrar(
            new(contrato.Id, otro.Id, Guid.NewGuid(), Guid.NewGuid()), tipos[0].Id,
            new(null, "Empresa de prueba", null), hoy, hoy.AddDays(10), false, null,
            new($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)), Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime), default);
        await db.SaveChangesAsync();
        var despacho = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despacho.DespacharTenantAsync(tce.Id, default);
        var antes = await db.CambiosCumplimientoInbound.CountAsync();

        await PublicarPasadaAsync(arnes, despacho, tce.Id, hoy);
        using var reinicio = arnes.Servicios.CreateScope();
        await reinicio.ServiceProvider.GetRequiredService<PublicadorCumplimientoInbound>().PublicarAsync(hoy, default);
        (await despacho.DespacharTenantAsync(tce.Id, default)).Should().Be(0);
        var claves = await db.EventosBandejaSalida.Where(e => e.Tipo == RecalcularCumplimientoInbound.TipoEstable)
            .Select(e => e.ClaveIdempotencia).ToListAsync();
        claves.Should().BeEquivalentTo([diario, $"dia:exigencia-04:origen-2:{hoy.DayNumber}:{contrato.Id:N}"]);
        (await db.CambiosCumplimientoInbound.CountAsync()).Should().Be(antes, "si el estado ya era correcto no hay una transición");
        var fila = await db.EstadosCumplimientoInbound.AsNoTracking().SingleAsync(e => e.TipoDocumentoId == tipos[0].Id);
        fila.Causa.Should().Be(nameof(CausaNoAptitudInbound.SinDocumentoValidado));
    }

    [Fact]
    public async Task Conservar_tras_rechazar_y_retirar_solo_acredita_subidas_propias_posteriores_al_corte_heredado()
    {
        var inicio = DiaDeNegocio.Hoy();
        var reloj = new Reloj(inicio);
        var tce = new Tenant("Tenant TCE del contrato");
        var tec = new Tenant("Tenant TEC de la reincorporación");
        var otroTec = new Tenant("Tenant TEC de la evidencia ajena");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec, otroTec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, inicio, reloj, conEvidencias: false);
        var otra = new Empresa("Otra Empresa contratista de prueba", "B10380202");
        db.Empresas.Add(otra);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        var repositorio = new EvidenciaInboundRepository(db, reloj);
        var empresa = contrato.EmpresaContratistaId;
        var usuario = Guid.NewGuid();
        await AportarAsync(tec.Id, tipos[0]);
        await AportarAsync(otroTec.Id, tipos[2]);
        var trabajadorAjeno = Guid.NewGuid();
        await repositorio.AgregarAsync(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, otroTec.Id, Guid.NewGuid(), Guid.NewGuid()), tipos[3].Id,
            new EvidenciaInbound.Sujeto(trabajadorAjeno, "Sujeto de prueba", "12345678Z"), inicio, inicio.AddDays(15),
            true, ConclusionAptitud.Apto, new($"{Guid.NewGuid():N}/apto.pdf", new string('c', 64)), usuario, reloj.GetUtcNow().UtcDateTime), CancellationToken.None);
        await GuardarYDespacharAsync();

        var iniciales = await db.EstadosCumplimientoInbound.AsNoTracking()
            .Where(e => e.ParticipacionId == contrato.Participaciones.Single().Id).ToListAsync();
        iniciales.Single(e => e.TipoDocumentoId == tipos[0].Id).Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        iniciales.Single(e => e.TipoDocumentoId == tipos[2].Id).Causa.Should()
            .Be(nameof(CausaNoAptitudInbound.SinDocumentoValidado), "el Tenant TEC ajeno tampoco acredita antes del primer corte");
        iniciales.Should().NotContain(e => e.TrabajadorOrigenId == trabajadorAjeno);

        contrato.AnadirParticipacion(otra.Id, inicio);
        contrato.RetirarParticipacion(empresa, inicio, usuario, reloj.GetUtcNow().UtcDateTime);
        await GuardarYDespacharAsync();
        reloj.FijarDia(inicio.AddDays(1));
        var corte = reloj.GetUtcNow().UtcDateTime;
        contrato.AnadirParticipacion(empresa, inicio.AddDays(1), TratamientoRequisitosReingreso.Rechazar, usuario, corte);
        await GuardarYDespacharAsync();
        reloj.FijarInstante(corte.AddHours(1));
        await AportarAsync(tec.Id, tipos[1]);
        await AportarAsync(otroTec.Id, tipos[2]);
        await GuardarYDespacharAsync();

        reloj.FijarDia(inicio.AddDays(2));
        contrato.RetirarParticipacion(empresa, inicio.AddDays(2), usuario, reloj.GetUtcNow().UtcDateTime);
        await GuardarYDespacharAsync();
        reloj.FijarDia(inicio.AddDays(3));
        var nueva = contrato.AnadirParticipacion(empresa, inicio.AddDays(3), TratamientoRequisitosReingreso.Conservar,
            usuario, reloj.GetUtcNow().UtcDateTime);
        await GuardarYDespacharAsync();

        var estados = await db.EstadosCumplimientoInbound.AsNoTracking().Where(e => e.ParticipacionId == nueva.Id)
            .ToDictionaryAsync(e => e.TipoDocumentoId);
        estados[tipos[0].Id].Causa.Should().Be(nameof(CausaNoAptitudInbound.SinDocumentoValidado));
        estados[tipos[1].Id].Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));
        estados[tipos[2].Id].Causa.Should().Be(nameof(CausaNoAptitudInbound.SinDocumentoValidado));

        Task AportarAsync(Guid origen, TipoDocumento tipo)
        {
            var ahora = reloj.GetUtcNow().UtcDateTime;
            return repositorio.AgregarAsync(EvidenciaInbound.Registrar(
                new EvidenciaInbound.Procedencia(contrato.Id, origen, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
                new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), inicio, inicio.AddDays(15), false, null,
                new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
                usuario, ahora, subidoEnUtc: ahora.AddMinutes(-1)), CancellationToken.None);
        }

        async Task GuardarYDespacharAsync()
        {
            await db.SaveChangesAsync();
            await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        }
    }

    [Fact]
    public async Task La_reincorporacion_que_hereda_el_Tenant_TEC_publica_un_solo_recalculo()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de la reincorporación");
        var tec = new Tenant("Tenant TEC de la reincorporación");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, hoy, reloj, fechaFin: hoy, conEvidencias: false);
        var anterior = contrato.Participaciones.Single();
        var otra = new Empresa("Otra Empresa contratista de prueba", "B10380202");
        db.Empresas.Add(otra);
        await db.SaveChangesAsync();
        contrato.AnadirParticipacion(otra.Id, contrato.FechaInicio);
        contrato.RetirarParticipacionPorId(anterior.Id, hoy.AddDays(-1), Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(2, "solo el alta y la retirada");

        var nueva = contrato.AnadirParticipacion(contrato.EmpresaContratistaId, hoy, TratamientoRequisitosReingreso.Conservar,
            Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        var tipo = tipos[0].Id;
        var estado = await db.EstadosCumplimientoInbound.SingleAsync(e => e.TipoDocumentoId == tipo);
        estado.ParticipacionId.Should().Be(nueva.Id);
        estado.Estado.Should().Be(nameof(EstadoAptitudInbound.NoApto));
    }

    [Fact]
    public async Task La_pasada_diaria_retira_la_proyeccion_al_pasar_el_fin_pactado_del_contrato()
    {
        // Solo el día de partida sale del reloj real, como en los tests vecinos: la siembra, el despacho, la pasada y la
        // consulta leen el Reloj del arnés, fijado a las 9:00. Se ancla en hoy para no alejar ese Reloj del now() de la base.
        var ultimoDia = DiaDeNegocio.Hoy();
        var diaSiguiente = ultimoDia.AddDays(1);
        var reloj = new Reloj(ultimoDia);
        var tce = new Tenant("Tenant TCE de fin pactado");
        var tec = new Tenant("Tenant TEC de fin pactado");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, ultimoDia, reloj, fechaFin: ultimoDia);
        var otraEmpresa = new Empresa("Otra Empresa contratista de prueba", "B10380202");
        contexto.Empresas.Add(otraEmpresa);
        await contexto.SaveChangesAsync();
        var vencidoSinProyeccion = ContratoAcceso.Crear(contrato.ClienteEmpresarialId, contrato.CentroId,
            otraEmpresa.Id, ultimoDia.AddDays(-10), ultimoDia.AddDays(-1), null);
        vencidoSinProyeccion.VincularTenantContratista(tec.Id);
        contexto.ContratosAcceso.Add(vencidoSinProyeccion);
        await contexto.SaveChangesAsync();
        // Cada evidencia sembrada registra un recálculo por veredicto de su contrato; el contrato vencido no registra ninguno.
        var pendientes = await contexto.EventosBandejaSalida.AsNoTracking()
            .Where(e => e.Estado == EstadoEventoBandejaSalida.Pendiente).ToListAsync();
        pendientes.Where(e => e.Tipo == RecalcularCumplimientoInbound.TipoVigencia).Select(e => e.AgregadoId)
            .Should().BeEquivalentTo([contrato.Id, vencidoSinProyeccion.Id]);
        pendientes.Where(e => e.Tipo != RecalcularCumplimientoInbound.TipoVigencia).Should()
            .HaveCount(await contexto.EvidenciasInbound.CountAsync()).And.OnlyContain(e =>
            e.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto && e.AgregadoId == contrato.Id);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(pendientes.Count);
        var proyectados = await contexto.EstadosCumplimientoInbound.AsNoTracking().ToListAsync();
        proyectados.Should().NotBeEmpty().And.OnlyContain(e => e.ContratoAccesoId == contrato.Id && e.Estado != null);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipos[0].Id, ultimoDia);
        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, ultimoDia);
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(apto);

        reloj.FijarDia(diaSiguiente);
        await PublicarPasadaAsync(arnes, despachador, tce.Id, diaSiguiente);

        var evento = (await contexto.EventosBandejaSalida.AsNoTracking()
            .Where(e => e.Tipo == RecalcularCumplimientoInbound.TipoEstable).ToListAsync()).Should().ContainSingle().Which;
        evento.AgregadoId.Should().Be(contrato.Id);
        evento.ClaveIdempotencia.Should().Be($"dia:exigencia-04:{diaSiguiente.DayNumber}:{contrato.Id:N}");
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(apto);
        (await handler.Handle(consulta with { Fecha = diaSiguiente }, CancellationToken.None)).Should().BeNull();

        // La baja deja cada fila sin estado y cierra con una fila de historial fechada el día de la pasada, que aquí es el
        // primer día fuera del contrato.
        // Las filas de solo estado actual (salud) no llevan historial.
        var retirados = await contexto.EstadosCumplimientoInbound.AsNoTracking().ToListAsync();
        retirados.Select(e => e.Id).Should().BeEquivalentTo(proyectados.Select(e => e.Id));
        retirados.Should().OnlyContain(e => e.Estado == null);
        var conHistorial = proyectados.Where(e => !e.SoloEstadoActual).Select(e => e.Id).ToList();
        conHistorial.Should().NotBeEmpty();
        var cierres = await contexto.CambiosCumplimientoInbound.AsNoTracking().Where(c => c.Estado == null).ToListAsync();
        cierres.Select(c => c.EstadoCumplimientoId).Should().BeEquivalentTo(conHistorial);
        cierres.Should().OnlyContain(c => c.FechaEfecto == diaSiguiente && c.Causa == null && c.Vencimiento == null);
    }

    [Theory]
    [InlineData(3, 29, false)]
    [InlineData(3, 29, true)]
    [InlineData(10, 25, false)]
    [InlineData(10, 25, true)]
    public async Task El_cambio_registrado_antes_de_medianoche_y_confirmado_despues_no_reescribe_el_dia(
        int mes, int dia, bool ampliar)
    {
        var fecha = new DateOnly(2026, mes, dia);
        var medianoche = DiaDeNegocio.InicioEnUtc(fecha.AddDays(1));
        var reloj = new Reloj(fecha);
        var tce = new Tenant("Tenant TCE de vigencias");
        var tec = new Tenant("Tenant TEC de vigencias");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        using var otro = arnes.Servicios.CreateScope();
        var escritor = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var lector = otro.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(escritor, tec.Id, fecha, reloj);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(lector, lector, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipos[0].Id, fecha);
        var ayer = fecha.AddDays(-1);
        if (ampliar)
        {
            contrato.Actualizar(ayer, CambioNotasContrato.Conservar, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
            await escritor.SaveChangesAsync();
            (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        }
        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, fecha);
        var esperado = ampliar ? null : apto;
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(esperado);

        reloj.FijarInstante(medianoche.AddMinutes(-1));
        await escritor.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await escritor.Database.BeginTransactionAsync();
            if (ampliar)
                contrato.Renovar(fecha.AddDays(10), Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
            else
                contrato.Actualizar(ayer, CambioNotasContrato.Conservar, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
            await escritor.SaveChangesAsync();
            (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(0);
            reloj.FijarInstante(medianoche.AddMinutes(1));
            (await handler.Handle(consulta, CancellationToken.None)).Should().Be(esperado);
            await tx.CommitAsync();
        });

        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(esperado);
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(esperado);
        var ultima = await lector.VigenciasCumplimientoInbound.OrderByDescending(v => v.Revision).FirstAsync();
        ultima.FechaEfecto.Should().Be(fecha.AddDays(1));
        ultima.FechaFin.Should().Be(contrato.FechaFin);
        (await handler.Handle(consulta with { Fecha = fecha.AddDays(1) }, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Revertir_no_publica_y_despachar_en_orden_inverso_solo_observa_el_ultimo_fin_confirmado()
    {
        var fecha = DiaDeNegocio.Hoy();
        var reloj = new Reloj(fecha);
        var tce = new Tenant("Tenant TCE de avisos");
        var tec = new Tenant("Tenant TEC de avisos");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, fecha, reloj);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        reloj.FijarDia(fecha.AddDays(1));
        var pendientes = db.EventosBandejaSalida.AsNoTracking().Where(e => e.Estado == EstadoEventoBandejaSalida.Pendiente);
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            contrato.Actualizar(fecha.AddDays(-1), CambioNotasContrato.Conservar, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync();
            (await pendientes.CountAsync()).Should().Be(1);
            await tx.RollbackAsync();
        });
        db.ChangeTracker.Clear();
        (await pendientes.AnyAsync()).Should().BeFalse();
        var actual = await db.ContratosAcceso.AsTracking().Include(c => c.Participaciones).SingleAsync();
        actual.FechaFin.Should().BeNull();
        actual.Actualizar(fecha.AddDays(-1), CambioNotasContrato.Conservar, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync();
        var primero = await pendientes.SingleAsync();
        primero.Tipo.Should().Be(RecalcularCumplimientoInbound.TipoVigencia);
        using var datos = JsonDocument.Parse(primero.Payload);
        datos.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("ContratoAccesoId");
        datos.RootElement.GetProperty("ContratoAccesoId").GetGuid().Should().Be(contrato.Id);
        actual.Renovar(fecha.AddDays(10), Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync();
        var segundo = await pendientes.SingleAsync(e => e.Id != primero.Id);
        await despachador.DespacharEventoAsync(tce.Id, segundo.Id, CancellationToken.None);
        await despachador.DespacharEventoAsync(tce.Id, primero.Id, CancellationToken.None);
        (await pendientes.AnyAsync()).Should().BeFalse();
        var vigencias = await db.VigenciasCumplimientoInbound.OrderBy(v => v.Revision).ToListAsync();
        vigencias.Should().HaveCount(2);
        vigencias[1].FechaFin.Should().Be(actual.FechaFin);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(db, db, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        (await handler.Handle(new(contrato.Id, contrato.Participaciones.Single().Id, null, tipos[0].Id, fecha),
            CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, fecha));
    }

    [Theory]
    [InlineData(3, 29, false)]
    [InlineData(3, 29, true)]
    [InlineData(10, 25, false)]
    [InlineData(10, 25, true)]
    public async Task Inspeccion_detenida_antes_del_compartido_relee_el_dia_cerrado_tras_renovar_o_cambiar_salud(
        int mes, int dia, bool salud)
    {
        var fecha = new DateOnly(2026, mes, dia);
        var medianoche = DiaDeNegocio.InicioEnUtc(fecha.AddDays(1));
        var reloj = new Reloj(fecha);
        var tce = new Tenant("Tenant TCE de lectura");
        var tec = new Tenant("Tenant TEC de lectura");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        using var otro = arnes.Servicios.CreateScope();
        var escritor = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var lector = otro.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        if (salud)
            await GuionesVueltaInbound.EjecutarAsync(arnes.CadenaPropietario, "04-abrir.sql");
        var inicial = salud ? fecha : fecha.AddDays(-1);
        reloj.FijarDia(inicial);
        var (contrato, tipos) = await SembrarAsync(escritor, tec.Id, inicial, reloj, fechaFin: salud ? null : inicial);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        var tipo = tipos[salud ? 3 : 0].Id;
        var evidencia = await escritor.EvidenciasInbound.SingleAsync(e => e.TipoDocumentoId == tipo);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            evidencia.TrabajadorOrigenId, tipo, fecha);
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var pausa = new LecturaConPausa(lector, plazo.Token);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(pausa, lector, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        reloj.FijarInstante(medianoche.AddMinutes(-1));
        var lectura = handler.Handle(consulta, plazo.Token);
        try
        {
            await pausa.AntesDelCerrojo.Task.WaitAsync(plazo.Token);
            reloj.FijarInstante(medianoche.AddMinutes(1));
            if (salud)
            {
                evidencia.Rechazar(CausaRechazoEvidenciaInbound.DatosErroneos, "Motivo de prueba", Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
                await new EvidenciaInboundRepository(escritor, reloj).RegistrarCambioDeVeredictoAsync(evidencia, plazo.Token);
            }
            else
                contrato.Renovar(fecha.AddDays(8), Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
            await escritor.SaveChangesAsync(plazo.Token);
            (await despachador.DespacharTenantAsync(tce.Id, plazo.Token)).Should().Be(1);
        }
        finally
        {
            pausa.Continuar.TrySetResult();
        }
        (await lectura).Should().BeNull();
        (await handler.Handle(consulta, plazo.Token)).Should().BeNull();
        var abierta = await handler.Handle(consulta with { Fecha = fecha.AddDays(1) }, plazo.Token);
        if (salud)
            abierta.Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, null, null));
        else
        {
            abierta.Should().BeNull("la renovación tras el hueco requiere una nueva observación");
            (await handler.Handle(consulta with { Fecha = inicial }, plazo.Token)).Should()
                .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, inicial));
            (await lector.VigenciasCumplimientoInbound.MaxAsync(v => v.InicioCobertura, plazo.Token)).Should().Be(fecha.AddDays(1));
        }
    }

    private sealed class LecturaConPausa(IEstadoCumplimientoInboundQueryContext contexto, CancellationToken plazo)
        : IEstadoCumplimientoInboundQueryContext
    {
        public TaskCompletionSource AntesDelCerrojo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continuar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IQueryable<VigenciaCumplimientoInbound> VigenciasCumplimientoInbound => contexto.VigenciasCumplimientoInbound;
        public IQueryable<EstadoCumplimientoInbound> EstadosCumplimientoInbound => contexto.EstadosCumplimientoInbound;
        public IQueryable<CambioCumplimientoInbound> CambiosCumplimientoInbound => contexto.CambiosCumplimientoInbound;
        public Task<T> EnLecturaConfirmadaAsync<T>(Func<CancellationToken, Task<T>> lectura, CancellationToken ct) =>
            contexto.EnLecturaConfirmadaAsync(lectura, ct);

        public async Task EsperarRecalculoAsync(Guid contratoId)
        {
            AntesDelCerrojo.TrySetResult();
            await Continuar.Task.WaitAsync(plazo);
            await contexto.EsperarRecalculoAsync(contratoId);
        }
    }

    [Theory]
    [InlineData(3, 29)]
    [InlineData(10, 25)]
    public async Task Inspeccion_espera_la_confirmacion_del_recalculo_antes_de_leer_el_dia_cerrado(int mes, int dia)
    {
        var lunes = new DateOnly(2026, mes, dia);
        var medianoche = DiaDeNegocio.InicioEnUtc(lunes.AddDays(1));
        var reloj = new Reloj(lunes);
        var tce = new Tenant("Tenant TCE de Inspección");
        var tec = new Tenant("Tenant TEC de Inspección");
        var valorado = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, s =>
        {
            s.RemoveAll<ISuscriptorEventoBandejaSalida>();
            s.AddScoped<SuscriptorCumplimientoInbound>();
            s.AddScoped<ISuscriptorEventoBandejaSalida>(sp => new SuscriptorConPausa(
                sp.GetRequiredService<SuscriptorCumplimientoInbound>(), async (evento, ct) =>
                {
                    if (evento.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto)
                    {
                        var escritor = sp.GetRequiredService<CaeManagerDbContext>();
                        valorado.TrySetResult(((NpgsqlConnection)escritor.Database.GetDbConnection()).ProcessID);
                        await liberar.Task.WaitAsync(ct);
                    }
                }));
        }, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, lunes, reloj, conEvidencias: false);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        await PublicarPasadaAsync(arnes, despachador, tce.Id, lunes);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipos[0].Id, lunes);
        (await handler.Handle(consulta, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.NoApto);

        reloj.FijarInstante(medianoche.AddSeconds(-1));
        var vencimiento = lunes.AddDays(30);
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipos[0].Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), lunes.AddDays(-1), vencimiento,
            false, null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await new EvidenciaInboundRepository(contexto, reloj).AgregarAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();

        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var despacho = despachador.DespacharTenantAsync(tce.Id, plazo.Token);
        Task<CumplimientoInboundAFechaDto?> primera;
        try
        {
            var pid = await valorado.Task.WaitAsync(TimeSpan.FromSeconds(20));
            reloj.FijarInstante(medianoche.AddSeconds(1));
            primera = handler.Handle(consulta, plazo.Token);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(arnes.CadenaPropietario, pid, primera,
                "Inspección debe esperar al recálculo del lunes que aún no ha confirmado");
        }
        finally
        {
            liberar.TrySetResult();
            await despacho;
        }

        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, vencimiento);
        (await primera).Should().Be(apto);
        (await handler.Handle(consulta, plazo.Token)).Should().Be(apto);
    }

    [Theory]
    [InlineData(3, 29)]
    [InlineData(10, 25)]
    public async Task Dos_recalculos_del_mismo_contrato_se_serializan_y_se_despachan_sin_reintentos(int mes, int dia)
    {
        var hoy = new DateOnly(2026, mes, dia);
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de recálculos concurrentes");
        var tec = new Tenant("Tenant TEC de recálculos concurrentes");
        var bloqueoTomado = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var liberar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid primerId = default;
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, s =>
        {
            s.RemoveAll<ISuscriptorEventoBandejaSalida>();
            s.AddScoped<SuscriptorCumplimientoInbound>();
            s.AddScoped<ISuscriptorEventoBandejaSalida>(sp => new SuscriptorConPausa(
                sp.GetRequiredService<SuscriptorCumplimientoInbound>(), async (evento, ct) =>
                {
                    if (evento.Id == primerId)
                    {
                        var contextoDelDespacho = sp.GetRequiredService<CaeManagerDbContext>();
                        bloqueoTomado.TrySetResult(((NpgsqlConnection)contextoDelDespacho.Database.GetDbConnection()).ProcessID);
                        await liberar.Task.WaitAsync(ct);
                    }
                }));
        }, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, hoy, reloj, conEvidencias: false);
        var bandeja = ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>();
        bandeja.Registrar(new RecalcularCumplimientoInbound(contrato.Id, "primer-recalculo"));
        bandeja.Registrar(new RecalcularCumplimientoInbound(contrato.Id, "segundo-recalculo"));
        await contexto.SaveChangesAsync();
        var eventos = await contexto.EventosBandejaSalida.AsNoTracking()
            .Where(e => e.Tipo == RecalcularCumplimientoInbound.TipoEstable).ToListAsync();
        primerId = eventos.Single(e => e.ClaveIdempotencia == "primer-recalculo").Id;
        var segundoId = eventos.Single(e => e.ClaveIdempotencia == "segundo-recalculo").Id;
        (await contexto.EstadosCumplimientoInbound.AnyAsync()).Should().BeFalse();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        using var plazo = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var medianoche = DiaDeNegocio.InicioEnUtc(hoy.AddDays(1));
        var antes = medianoche.AddSeconds(-1);
        var despues = medianoche.AddSeconds(1);
        reloj.FijarInstante(antes);
        var despachos = new List<Task> { despachador.DespacharEventoAsync(tce.Id, primerId, plazo.Token) };
        try
        {
            var pid = await bloqueoTomado.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var segundo = despachador.DespacharEventoAsync(tce.Id, segundoId, plazo.Token);
            despachos.Add(segundo);
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(arnes.CadenaPropietario, pid, segundo,
                "el segundo recálculo espera el cerrojo transaccional del contrato");
            // El primero ya valoró y aún no guardó su marca. El segundo ya empezó, pero sigue esperando el cerrojo.
            reloj.FijarInstante(despues);
        }
        finally
        {
            liberar.TrySetResult();
            await Task.WhenAll(despachos);
        }

        eventos = await contexto.EventosBandejaSalida.AsNoTracking()
            .Where(e => e.Tipo == RecalcularCumplimientoInbound.TipoEstable).ToListAsync();
        eventos.Should().HaveCount(2).And.OnlyContain(e => e.Estado == EstadoEventoBandejaSalida.Despachado && e.Intentos == 0);
        var marcas = await contexto.ProcesamientosEventoBandejaSalida.ToDictionaryAsync(p => p.EventoId, p => p.ProcesadoEnUtc);
        marcas.Keys.Should().BeEquivalentTo([primerId, segundoId]);
        marcas[primerId].Should().Be(antes, "la marca conserva el instante de la valoración aunque se guarde mañana");
        marcas[segundoId].Should().Be(despues, "el día de proceso se fija después de adquirir el cerrojo");
        var filas = await contexto.EstadosCumplimientoInbound.AsNoTracking().ToListAsync();
        filas.Select(f => f.TipoDocumentoId).Should().BeEquivalentTo(tipos.Where(t => !t.RevelaSalud).Select(t => t.Id));
        filas.Should().OnlyContain(f => f.ContratoAccesoId == contrato.Id && f.Revision == 1);
        var cambios = await contexto.CambiosCumplimientoInbound.AsNoTracking().ToListAsync();
        cambios.Select(c => c.EstadoCumplimientoId).Should().BeEquivalentTo(filas.Select(f => f.Id));
        cambios.Should().OnlyContain(c => c.Revision == 1);
        cambios.Should().OnlyContain(c => c.FechaEfecto == hoy);
    }

    [Fact]
    public async Task Ambos_cerrojos_exigen_transaccion_y_la_FK_impide_cruzar_Tenants_TCE()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de origen");
        var otro = new Tenant("Otro Tenant TCE");
        var tec = new Tenant("Tenant TEC vinculado");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, otro, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, _) = await SembrarAsync(db, tec.Id, hoy, reloj, conEvidencias: false);
        Func<Task> exclusivo = () => ((IEstadoCumplimientoInboundContext)db).SerializarRecalculoAsync(contrato.Id);
        Func<Task> compartido = () => ((IEstadoCumplimientoInboundQueryContext)db).EsperarRecalculoAsync(contrato.Id);
        await exclusivo.Should().ThrowAsync<InvalidOperationException>();
        await compartido.Should().ThrowAsync<InvalidOperationException>();
        await arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>().DespacharTenantAsync(tce.Id, CancellationToken.None);
        (await db.VigenciasCumplimientoInbound.SingleAsync()).TenantId.Should().Be(tce.Id);

        using var tenantAjeno = AmbitoTenantExplicito.Establecer(otro.Id);
        using var segundo = arnes.Servicios.CreateScope();
        var ajeno = segundo.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await ajeno.VigenciasCumplimientoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        ajeno.VigenciasCumplimientoInbound.Add(VigenciaCumplimientoInbound.Observar(contrato, hoy, null, null)!);
        var guardar = () => ajeno.SaveChangesAsync();
        var error = (await guardar.Should().ThrowAsync<DbUpdateException>()).Which;
        error.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
    }

    [Fact]
    public async Task El_cierre_da_de_baja_el_veredicto_de_la_ranura_anterior_tras_renovar_con_hueco()
    {
        var hoy = DiaDeNegocio.Hoy();
        var fin = hoy.AddDays(-3);
        var reloj = new Reloj(fin);
        var tce = new Tenant("Tenant TCE de la renovación");
        var tec = new Tenant("Tenant TEC de la renovación");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, fin, reloj, fechaFin: fin);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        reloj.FijarDia(fin.AddDays(1));
        await PublicarPasadaAsync(arnes, despachador, tce.Id, fin.AddDays(1));

        reloj.FijarDia(hoy);
        var vencimiento = hoy.AddDays(20);
        contrato.Renovar(vencimiento, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync();
        var tipo = tipos[0].Id;
        // El escritor anterior actualiza la proyección y su historial, pero desconoce las vigencias.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await ((IEstadoCumplimientoInboundContext)db).SerializarRecalculoAsync(contrato.Id);
            var estado = await db.EstadosCumplimientoInbound.AsTracking().SingleAsync(e => e.TipoDocumentoId == tipo);
            estado.Estado.Should().BeNull();
            var cambio = estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, vencimiento, hoy)!;
            db.CambiosCumplimientoInbound.Add(cambio).Property(c => c.FechadoAlProcesar).CurrentValue = false;
            await db.SaveChangesAsync();
            // Si el montaje cruzó medianoche, el día de la transición lo fija PostgreSQL.
            hoy = await db.CambiosCumplimientoInbound.Where(c => c.Id == cambio.Id).Select(c => c.FechaEfecto).SingleAsync();
            await tx.CommitAsync();
        });

        reloj.FijarDia(hoy);
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        var consulta = new ObtenerCumplimientoInboundAFechaQueryHandler(db, db, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var pregunta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id, null, tipo, hoy);
        (await consulta.Handle(pregunta with { Fecha = hoy.AddDays(-1) }, CancellationToken.None)).Should().BeNull();
        (await consulta.Handle(pregunta, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.Apto);

        contrato.Finalizar(hoy, hoy);
        ambito.ServiceProvider.GetRequiredService<IBandejaSalidaEventos>().Registrar(new ContratoAccesoFinalizado(
            contrato.Id, contrato.CentroId, contrato.EmpresaContratistaId, hoy));
        await db.SaveChangesAsync();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        reloj.FijarDia(hoy.AddDays(1));
        (await consulta.Handle(pregunta with { Fecha = hoy.AddDays(1) }, CancellationToken.None)).Should().BeNull();
        (await consulta.Handle(pregunta, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task La_ranura_anterior_no_descarta_avisos_ni_retrotrae_cambios_documentales()
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de la ranura anterior");
        var tec = new Tenant("Tenant TEC de la ranura anterior");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var db = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(db, tec.Id, hoy, reloj);
        var aviso = await db.EventosBandejaSalida.AsTracking().SingleAsync(e => e.Tipo == RecalcularCumplimientoInbound.TipoVigencia);
        var intentoAnterior = reloj.GetUtcNow().UtcDateTime;
        aviso.MarcarDespachado(intentoAnterior);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var conservado = await db.EventosBandejaSalida.AsNoTracking().SingleAsync(e => e.Id == aviso.Id);
        conservado.Estado.Should().Be(EstadoEventoBandejaSalida.Pendiente);
        conservado.DespachadoEnUtc.Should().BeNull();
        conservado.SiguienteIntentoEnUtc.Should().Be(intentoAnterior.AddMinutes(2));
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        reloj.FijarInstante(intentoAnterior.AddMinutes(1));
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        (await db.ProcesamientosEventoBandejaSalida.AnyAsync(p => p.EventoId == aviso.Id)).Should().BeFalse();
        reloj.FijarInstante(intentoAnterior.AddMinutes(2));
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        (await db.EventosBandejaSalida.AsNoTracking().SingleAsync(e => e.Id == aviso.Id)).Estado
            .Should().Be(EstadoEventoBandejaSalida.Despachado);
        (await db.ProcesamientosEventoBandejaSalida.AnyAsync(p => p.EventoId == aviso.Id)).Should().BeTrue();

        var tipo = tipos[0].Id;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await ((IEstadoCumplimientoInboundContext)db).SerializarRecalculoAsync(contrato.Id);
            var estado = await db.EstadosCumplimientoInbound.AsTracking().SingleAsync(e => e.TipoDocumentoId == tipo);
            var baja = estado.Aplicar(null, null, null, hoy.AddDays(-5))!;
            // El escritor anterior omite la columna y se aplica el valor por defecto de PostgreSQL.
            db.CambiosCumplimientoInbound.Add(baja).Property(c => c.FechadoAlProcesar).CurrentValue = false;
            var antes = DiaDeNegocio.Hoy();
            await db.SaveChangesAsync();
            var guardada = await db.CambiosCumplimientoInbound.AsNoTracking().SingleAsync(c => c.Id == baja.Id);
            new[] { antes, DiaDeNegocio.Hoy() }.Should().Contain(guardada.FechaEfecto);
            await tx.CommitAsync();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_historial_solo_admite_insercion_y_el_borrado_excepcional_del_superusuario(bool vigencias)
    {
        var hoy = DiaDeNegocio.Hoy();
        var reloj = new Reloj(hoy);
        var tce = new Tenant("Tenant TCE de historial");
        var tec = new Tenant("Tenant TEC de historial");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        await SembrarAsync(contexto, tec.Id, hoy, reloj);
        await arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>().DespacharTenantAsync(tce.Id, CancellationToken.None);
        var actualizar = vigencias
            ? """UPDATE "VigenciasCumplimientoInbound" SET "Revision" = "Revision" + 1"""
            : """UPDATE "CambiosCumplimientoInbound" SET "Revision" = "Revision" + 1""";
        var borrar = vigencias ? """DELETE FROM "VigenciasCumplimientoInbound" """ : """DELETE FROM "CambiosCumplimientoInbound" """;
        var mensaje = vigencias ? "VigenciasCumplimientoInbound es de solo inserción" : "CambiosCumplimientoInbound es de solo inserción";
        Task<int> ContarAsync() => vigencias ? contexto.VigenciasCumplimientoInbound.CountAsync() : contexto.CambiosCumplimientoInbound.CountAsync();
        var filas = await ContarAsync();
        filas.Should().Be(vigencias ? 1 : 4);

        await using var propietario = new NpgsqlConnection(arnes.CadenaPropietario);
        await propietario.OpenAsync();
        await using var esSuper = new NpgsqlCommand("SELECT rolsuper FROM pg_roles WHERE rolname = current_user", propietario);
        (await esSuper.ExecuteScalarAsync()).Should().Be(true);

        foreach (var sentencia in new[] { actualizar, borrar })
            (await FalloAsync(() => contexto.Database.ExecuteSqlRawAsync(sentencia))).MessageText.Should().NotContain(mensaje);

        // El arnés usa una base aislada. El privilegio temporal hace que la aserción llegue al disparador.
        await EjecutarComoPropietarioAsync(vigencias
                ? """GRANT UPDATE, DELETE ON TABLE public."VigenciasCumplimientoInbound" TO cae_app_runtime"""
                : """GRANT UPDATE, DELETE ON TABLE public."CambiosCumplimientoInbound" TO cae_app_runtime""");
        try
        {
            foreach (var sentencia in new[] { actualizar, borrar })
                (await FalloAsync(() => contexto.Database.ExecuteSqlRawAsync(sentencia))).MessageText.Should().Contain(mensaje);
        }
        finally
        {
            await EjecutarComoPropietarioAsync(vigencias
                ? """REVOKE UPDATE, DELETE ON TABLE public."VigenciasCumplimientoInbound" FROM cae_app_runtime"""
                : """REVOKE UPDATE, DELETE ON TABLE public."CambiosCumplimientoInbound" FROM cae_app_runtime""");
        }

        (await FalloAsync(() => EjecutarComoPropietarioAsync(actualizar))).MessageText.Should().Contain(mensaje);
        (await ContarAsync()).Should().Be(filas);
        (await EjecutarComoPropietarioAsync(borrar)).Should().Be(filas);

        async Task<int> EjecutarComoPropietarioAsync(string sql)
        {
            await using var orden = new NpgsqlCommand(sql, propietario);
            return await orden.ExecuteNonQueryAsync();
        }

        static async Task<PostgresException> FalloAsync(Func<Task<int>> sentencia)
        {
            var fallo = (await FluentActions.Awaiting(() => sentencia()).Should().ThrowAsync<PostgresException>()).Which;
            fallo.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
            return fallo;
        }
    }

    private static Task<ArnesDeArranqueRuntime> CrearArnesAsync(Reloj reloj, params Tenant[] tenants) =>
        CrearArnesAsync(reloj, null, tenants);

    private static async Task<ArnesDeArranqueRuntime> CrearArnesAsync(
        Reloj reloj, Action<IServiceCollection>? configurar, params Tenant[] tenants)
    {
        var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false, serviciosAdicionales: s =>
        {
            s.AddSingleton<TimeProvider>(reloj);
            s.AddScoped<IBandejaSalidaEventos, BandejaSalidaEventos>();
            s.AddScoped<IClavesDeBandejaSalida, ClavesDeBandejaSalida>();
            s.AddScoped<ITransaccionDeComando, TransaccionDeComando>();
            s.AddScoped<IContratosAccesoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IEvidenciasInboundQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<IPlantillasRequisitosQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddScoped<ITiposDocumentoQueryContext>(sp => sp.GetRequiredService<CaeManagerDbContext>());
            s.AddSingleton<DespachadorBandejaSalida>();
            s.AgregarCumplimientoInbound();
            configurar?.Invoke(s);
        });
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(arnes.CadenaPropietario).Options;
        await using var propietario = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), new TenantActualAmbiental());
        propietario.Tenants.AddRange(tenants);
        await propietario.SaveChangesAsync();
        // Estas pruebas miden el cumplimiento a partir de evidencias ya aceptadas y citan originales ficticios. Que una
        // aceptación exija un original legible lo prueba EvidenciasInboundBajoRuntimeTests; aquí, en la base propia de cada
        // prueba, se retira ese disparador con el rol propietario.
        await propietario.Database.ExecuteSqlRawAsync(
            """ALTER TABLE public."EvidenciasInbound" DISABLE TRIGGER enlazar_evidencia_anterior""");
        return arnes;
    }

    private static async Task PublicarPasadaAsync(ArnesDeArranqueRuntime arnes, DespachadorBandejaSalida despachador,
        Guid tenantId, DateOnly dia)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var publicador = ambito.ServiceProvider.GetRequiredService<PublicadorCumplimientoInbound>();
        await publicador.PublicarAsync(dia, CancellationToken.None);
        (await despachador.DespacharTenantAsync(tenantId, CancellationToken.None)).Should().Be(1);
    }

    private static async Task<(ContratoAcceso Contrato, TipoDocumento[] Tipos)> SembrarAsync(
        CaeManagerDbContext contexto, Guid tec, DateOnly hoy, Reloj reloj, DateOnly? fechaFin = null, bool conEvidencias = true,
        bool vinculadoAlCrear = true, bool pendienteDeConfirmar = false)
    {
        var cliente = Empresa.CrearComoCliente("Cliente empresarial de prueba", "B10380186", false, null, null);
        var contratista = new Empresa("Empresa contratista de prueba", "B10380194");
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de prueba");
        contexto.Empresas.AddRange(cliente, contratista);
        contexto.Centros.Add(centro);
        var tipos = new[] { Tipo("Seguro", 0), Tipo("Póliza", 1), Tipo("Licencia", 2), Tipo("Aptitud médica", 3, salud: true),
            Tipo("Autorización administrativa", 4) };
        tipos[4].EstablecerGrupo(GrupoTipoDocumento.HabilitacionesYOficios);
        contexto.TiposDocumento.AddRange(tipos);
        await contexto.SaveChangesAsync();

        var plantilla = PlantillaRequisitos.ParaCentro(centro.Id);
        foreach (var tipo in tipos)
            plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(OrigenRequisito.PropioTenant,
                ModoVigenciaRequisito.LaPoneElDocumento, null, tipo == tipos[4] ? 4 : null, true, null, DestinatarioRequisito.Todos,
                TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), fechaFin, null,
            pendienteDeConfirmar: pendienteDeConfirmar);
        if (vinculadoAlCrear)
            contrato.VincularTenantContratista(tec);
        contexto.PlantillasRequisitos.Add(plantilla);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();

        if (!conEvidencias)
            return (contrato, tipos);

        var repositorio = new EvidenciaInboundRepository(contexto, reloj);
        await DarAsync(tipos[0], hoy);
        await DarAsync(tipos[1], hoy.AddDays(-1));
        await DarAsync(tipos[3], hoy.AddDays(15), Guid.NewGuid());
        await DarAsync(tipos[4], hoy);
        await contexto.SaveChangesAsync();
        return (contrato, tipos);

        Task DarAsync(TipoDocumento tipo, DateOnly vence, Guid? trabajador = null) => repositorio.AgregarAsync(EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
            new EvidenciaInbound.Sujeto(trabajador, "Sujeto de prueba", trabajador.HasValue ? "12345678Z" : null),
            hoy.AddDays(-15), vence, tipo.RevelaSalud, tipo.RevelaSalud ? ConclusionAptitud.Apto : null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime), CancellationToken.None);

        static TipoDocumento Tipo(string nombre, int orden, bool salud = false) => new(nombre, null, false, orden,
            salud ? AmbitoAplicacion.Trabajador : AmbitoAplicacion.Empresa,
            sensibilidad: salud ? SensibilidadDocumental.CategoriaEspecialSalud : SensibilidadDocumental.SinDatosPersonales);
    }

    private sealed class SuscriptorConPausa(SuscriptorCumplimientoInbound suscriptor,
        Func<EventoBandejaSalidaLeido, CancellationToken, Task> pausar) : ISuscriptorEventoBandejaSalida
    {
        public string Nombre => suscriptor.Nombre;
        public bool Atiende(string tipo) => suscriptor.Atiende(tipo);

        public async Task<DateTime> ProcesarAsync(EventoBandejaSalidaLeido evento, CancellationToken cancellationToken)
        {
            var procesadoEnUtc = await suscriptor.ProcesarAsync(evento, cancellationToken);
            await pausar(evento, cancellationToken);
            return procesadoEnUtc;
        }
    }

    private sealed class Reloj(DateOnly dia) : TimeProvider
    {
        private DateTimeOffset _ahora = new(DiaDeNegocio.InicioEnUtc(dia).AddHours(9));
        public void FijarDia(DateOnly fecha) => FijarInstante(DiaDeNegocio.InicioEnUtc(fecha).AddHours(9));
        public void FijarInstante(DateTime instanteUtc) => _ahora = new(instanteUtc);
        public override DateTimeOffset GetUtcNow() => _ahora;
    }
}
