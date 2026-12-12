using System.Text.Json;
using CaeManager.Application.BandejaSalida;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RenovarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Application.Inbound.ContratosAcceso.Eventos;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Informes;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.TiposDocumento;
using CaeManager.Domain.BandejaSalida;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Inbound.Cumplimiento;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace CaeManager.IntegrationTests.Inbound.Cumplimiento;

public sealed class CumplimientoInboundBajoRuntimeTests
{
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
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(4, "hay cuatro veredictos registrados");

        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var filas = await contexto.EstadosCumplimientoInbound.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        filas.Should().HaveCount(5, "sin registrar el suscriptor, el despacho deja la proyección vacía");
        filas.Should().OnlyContain(f => f.TenantId == tce.Id && f.ParticipacionId == contrato.Participaciones.Single().Id);
        var alcance = new AlcanceDatosServiceFalso();
        var alVuelo = (await ValoracionCumplimientoInbound.ValorarCentroAsync(contexto, contexto, contexto, contexto,
            alcance, contrato.CentroId, hoy, CancellationToken.None)).Single().Requisitos;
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

        // La primera pasada tras vencer se procesa en D+3. D+1 y D+2 ya están cerrados.
        var diaDePasada = hoy.AddDays(3);
        reloj.FijarDia(diaDePasada);
        await PublicarPasadaAsync(arnes, despachador, tce.Id, diaDePasada);
        (await handler.Handle(consultaSalud, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta, CancellationToken.None)).Should().Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
        (await handler.Handle(consulta with { Fecha = hoy.AddDays(1) }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
        (await handler.Handle(consulta with { Fecha = diaDePasada }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, hoy));
        var consultaTolerancia = consulta with { TipoDocumentoId = tipos[4].Id, Fecha = hoy.AddDays(1) };
        (await handler.Handle(consultaTolerancia, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, hoy));
        (await handler.Handle(consultaTolerancia with { Fecha = diaDePasada }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.EnTolerancia, null, hoy));
        (await contexto.CambiosCumplimientoInbound.IgnoreQueryFilters().CountAsync()).Should().Be(6);

        var fueraDeCartera = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(clienteIds: []),
            new AutorizacionInboundQuePermite(), reloj);
        (await fueraDeCartera.Handle(consulta, CancellationToken.None)).Should().BeNull();

        var diaDeDespacho = diaDePasada.AddDays(1);
        reloj.FijarInstante(DiaDeNegocio.InicioEnUtc(diaDeDespacho).AddMinutes(-1));
        var evidencia = await contexto.EvidenciasInbound.SingleAsync(e => e.TipoDocumentoId == tipos[0].Id);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await new EvidenciaInboundRepository(contexto, reloj).RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();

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
        (await ajeno.EstadosCumplimientoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
        (await ajeno.CambiosCumplimientoInbound.IgnoreQueryFilters().AnyAsync()).Should().BeFalse();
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
        var avisos = await contexto.EventosIntegracion.AsNoTracking().Where(e => e.Estado == EstadoEventoBandejaSalida.Pendiente)
            .ToListAsync();
        avisos.Select(e => e.AgregadoId).Should().BeEquivalentTo(new[] { contratoA.Id, contratoB.Id });
        foreach (var aviso in avisos)
        {
            aviso.Tipo.Should().Be(RecalcularCumplimientoInbound.TipoPorVeredicto);
            aviso.VersionEsquema.Should().Be(1, "un veredicto de salud no tiene historial que fechar");
            using var datos = JsonDocument.Parse(aviso.Payload);
            datos.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(nameof(RecalcularCumplimientoInbound.ContratoAccesoId));
            datos.RootElement.GetProperty(nameof(RecalcularCumplimientoInbound.ContratoAccesoId)).GetGuid().Should().Be(aviso.AgregadoId);
        }

        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(2);

        var alcance = new AlcanceDatosServiceFalso(clienteIds: [contratoA.ClienteEmpresarialId]);
        var alVuelo = (await ValoracionCumplimientoInbound.ValorarCentroAsync(contexto, contexto, contexto, contexto, alcance,
            contratoA.CentroId, hoy, CancellationToken.None)).Single(c => c.Contrato.Id == contratoB.Id)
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

        noAptoA.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await repositorio.RegistrarCambioDeVeredictoAsync(noAptoA, CancellationToken.None);
        await contexto.SaveChangesAsync();
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(2);
        (await FilaBAsync()).Estado.Should().Be(nameof(EstadoAptitudInbound.Apto));

        Task<EstadoCumplimientoInbound> FilaBAsync() => contexto.EstadosCumplimientoInbound.AsNoTracking()
            .SingleAsync(e => e.ContratoAccesoId == contratoB.Id && e.TipoDocumentoId == tipo.Id && e.TrabajadorOrigenId == trabajador);

        EvidenciaInbound Conclusion(ContratoAcceso contrato, ConclusionAptitud conclusion) => EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
            new EvidenciaInbound.Sujeto(trabajador, "Sujeto de prueba", "12345678Z"), hoy.AddDays(-1), hoy.AddDays(15), true,
            conclusion, null, Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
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
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", usuario,
            reloj.GetUtcNow().UtcDateTime.AddMinutes(1));
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        evidencia.Validar(usuario, reloj.GetUtcNow().UtcDateTime.AddMinutes(2));
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();

        var avisos = await contexto.EventosIntegracion.AsNoTracking().ToListAsync();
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
    public async Task La_validacion_y_el_cierre_despachados_tras_medianoche_se_fechan_el_dia_de_proceso()
    {
        var diaDelVeredicto = DiaDeNegocio.Hoy();
        var reloj = new Reloj(diaDelVeredicto);
        var tce = new Tenant("Tenant TCE de fechas efectivas");
        var tec = new Tenant("Tenant TEC de fechas efectivas");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, diaDelVeredicto, reloj);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);

        // La Licencia no tiene evidencia sembrada, así que el despacho del día deja su requisito no apto. Una evidencia validada
        // solo cambia el estado del día de proceso.
        var tipo = tipos[2];
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipo.Id, diaDelVeredicto);
        (await handler.Handle(consulta, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.NoApto);
        var diaSiguiente = diaDelVeredicto.AddDays(1);
        var vencimiento = diaDelVeredicto.AddDays(30);
        var medianoche = DiaDeNegocio.InicioEnUtc(diaSiguiente);
        reloj.FijarInstante(medianoche.AddMinutes(-1));
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipo.Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), diaDelVeredicto.AddDays(-1),
            vencimiento, false, null,
            new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        await new EvidenciaInboundRepository(contexto, reloj).AgregarAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        (await contexto.EventosIntegracion.AsNoTracking().Where(e => e.Estado == EstadoEventoBandejaSalida.Pendiente)
            .Select(e => e.VersionEsquema).ToListAsync()).Should().Equal((short)2);

        reloj.FijarInstante(medianoche.AddSeconds(30));
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, vencimiento);
        (await handler.Handle(consulta, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.NoApto,
            "una acreditación procesada después de su día no se fecha en el pasado");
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

    [Fact]
    public async Task Un_rechazo_del_lunes_despachado_el_miercoles_conserva_el_apto_del_martes()
    {
        // Se ancla en hoy, como los tests vecinos, para no alejar el Reloj del arnés del now() de la base.
        var martes = DiaDeNegocio.Hoy();
        var lunes = martes.AddDays(-1);
        var miercoles = martes.AddDays(1);
        var reloj = new Reloj(lunes);
        var tce = new Tenant("Tenant TCE de rechazo tardío");
        var tec = new Tenant("Tenant TEC de rechazo tardío");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, lunes, reloj, conEvidencias: false);
        // Sin aviso propio: el primer recálculo del contrato es la pasada diaria del martes.
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipos[0].Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), lunes.AddDays(-15), miercoles.AddDays(30),
            false, null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), reloj.GetUtcNow().UtcDateTime);
        contexto.EvidenciasInbound.Add(evidencia);
        await contexto.SaveChangesAsync();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();

        // El rechazo del lunes todavía no está confirmado: la pasada del martes lee la evidencia aceptada y graba Apto.
        reloj.FijarDia(martes);
        await PublicarPasadaAsync(arnes, despachador, tce.Id, martes);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipos[0].Id, martes);
        (await handler.Handle(consulta, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.Apto);

        // Se confirma después de la pasada con el instante del lunes, y su aviso v2 queda sin despachar hasta el miércoles.
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", Guid.NewGuid(),
            DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        await new EvidenciaInboundRepository(contexto, reloj).RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();

        reloj.FijarDia(miercoles);
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(1);
        // La fila nace el martes. El rechazo solo cambia el miércoles.
        (await handler.Handle(consulta with { Fecha = lunes }, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.Apto);
        (await handler.Handle(consulta with { Fecha = miercoles }, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.NoApto);
    }

    [Fact]
    public async Task Un_rechazo_y_una_revalidacion_despachados_tarde_conservan_ambos_dias_cerrados()
    {
        // Los dos avisos se despachan el miércoles, cuando la evidencia ya está revalidada.
        var martes = DiaDeNegocio.Hoy();
        var lunes = martes.AddDays(-1);
        var miercoles = martes.AddDays(1);
        var reloj = new Reloj(lunes);
        var tce = new Tenant("Tenant TCE de revalidación tardía");
        var tec = new Tenant("Tenant TEC de revalidación tardía");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, lunes, reloj, conEvidencias: false);
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipos[0].Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), lunes.AddDays(-15), miercoles.AddDays(30),
            false, null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(lunes).AddHours(8));
        contexto.EvidenciasInbound.Add(evidencia);
        await contexto.SaveChangesAsync();
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipos[0].Id, lunes);

        await PublicarPasadaAsync(arnes, despachador, tce.Id, lunes);
        reloj.FijarDia(martes);
        await PublicarPasadaAsync(arnes, despachador, tce.Id, martes);
        foreach (var dia in new[] { lunes, martes })
            (await handler.Handle(consulta with { Fecha = dia }, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.Apto);

        var repositorio = new EvidenciaInboundRepository(contexto, reloj);
        evidencia.Rechazar(CausaRechazoAcreditacion.DatosErroneos, "Motivo de prueba", Guid.NewGuid(),
            DiaDeNegocio.InicioEnUtc(lunes).AddHours(10));
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        evidencia.Validar(Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(martes).AddHours(10));
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();

        reloj.FijarDia(miercoles);
        (await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None)).Should().Be(2);
        foreach (var dia in new[] { lunes, martes })
            (await handler.Handle(consulta with { Fecha = dia }, CancellationToken.None))!.Estado.Should()
                .Be(EstadoAptitudInbound.Apto, $"el {dia} ya estaba cerrado");
        (await handler.Handle(consulta with { Fecha = miercoles }, CancellationToken.None))!.Estado.Should()
            .Be(EstadoAptitudInbound.Apto, "la revalidación se procesa el miércoles");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Una_validacion_que_cruza_medianoche_conserva_el_mismo_dia_en_ambos_ordenes_de_entrega(bool validacionPrimero)
    {
        var lunes = DiaDeNegocio.Hoy();
        var medianoche = DiaDeNegocio.InicioEnUtc(lunes.AddDays(1));
        var reloj = new Reloj(lunes);
        var tce = new Tenant("Tenant TCE de despacho a medianoche");
        var tec = new Tenant("Tenant TEC de despacho a medianoche");
        Guid validacion = default;
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, s =>
        {
            s.RemoveAll<ISuscriptorEventoBandejaSalida>();
            s.AddScoped<SuscriptorCumplimientoInbound>();
            s.AddScoped<ISuscriptorEventoBandejaSalida>(sp => new SuscriptorConPausa(
                sp.GetRequiredService<SuscriptorCumplimientoInbound>(), (evento, _) =>
                {
                    if (evento.Id == validacion)
                        reloj.FijarInstante(medianoche.AddSeconds(1));
                    return Task.CompletedTask;
                }));
        }, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, lunes, reloj);
        var evidencias = await contexto.EvidenciasInbound.Where(e => e.ContratoAccesoId == contrato.Id)
            .ToDictionaryAsync(e => e.TipoDocumentoId, e => e.Id);
        var avisos = (await contexto.EventosIntegracion.AsNoTracking().Where(e => e.AgregadoId == contrato.Id
                && e.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto && e.VersionEsquema == 2).ToListAsync())
            .ToDictionary(a => JsonSerializer.Deserialize<RecalcularCumplimientoInbound>(a.Payload)!.EvidenciaId!.Value, a => a.Id);
        validacion = avisos[evidencias[tipos[0].Id]];
        var otro = avisos[evidencias[tipos[1].Id]];
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        reloj.FijarInstante(medianoche.AddSeconds(-1));
        foreach (var id in validacionPrimero ? new[] { validacion, otro } : new[] { otro, validacion })
            await despachador.DespacharEventoAsync(tce.Id, id, CancellationToken.None);
        (await contexto.ProcesamientosEventoBandejaSalida.AnyAsync(p => p.EventoId == otro)).Should().BeTrue();

        // El segundo aviso conserva la observación que hizo el primero antes de medianoche.
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id, null, tipos[0].Id, lunes);
        (await handler.Handle(consulta, CancellationToken.None))!.Estado.Should().Be(EstadoAptitudInbound.Apto);
        var marca = await contexto.ProcesamientosEventoBandejaSalida.SingleAsync(p => p.EventoId == validacion);
        marca.ProcesadoEnUtc.Should().Be(medianoche.AddSeconds(-1));
        (await contexto.EventosIntegracion.AsNoTracking().SingleAsync(e => e.Id == validacion))
            .DespachadoEnUtc.Should().Be(medianoche.AddSeconds(1));
    }

    [Fact]
    public async Task La_lectura_de_avisos_de_veredicto_devuelve_la_marca_de_proceso_de_este_suscriptor_y_no_la_de_otro()
    {
        // La marca de proceso pertenece a cada suscriptor y se distingue del instante de publicación.
        var martes = DiaDeNegocio.Hoy();
        var lunes = martes.AddDays(-1);
        var domingo = lunes.AddDays(-1);
        var reloj = new Reloj(domingo);
        var tce = new Tenant("Tenant TCE de marcas de proceso");
        var tec = new Tenant("Tenant TEC de marcas de proceso");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, domingo, reloj, conEvidencias: false);
        var evidencia = EvidenciaInbound.Registrar(
            new EvidenciaInbound.Procedencia(contrato.Id, tec.Id, Guid.NewGuid(), Guid.NewGuid()), tipos[0].Id,
            new EvidenciaInbound.Sujeto(null, "Empresa contratista de prueba", null), domingo.AddDays(-15), martes.AddDays(30),
            false, null, new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
            Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(domingo).AddHours(8));
        contexto.EvidenciasInbound.Add(evidencia);
        await contexto.SaveChangesAsync();

        // Dos avisos favorables registrados el domingo a horas distintas: el primero lo procesa este suscriptor el lunes, y
        // los dos los procesa otro suscriptor el domingo.
        var repositorio = new EvidenciaInboundRepository(contexto, reloj);
        reloj.FijarInstante(DiaDeNegocio.InicioEnUtc(domingo).AddHours(9));
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        reloj.FijarInstante(DiaDeNegocio.InicioEnUtc(domingo).AddHours(11));
        await repositorio.RegistrarCambioDeVeredictoAsync(evidencia, CancellationToken.None);
        await contexto.SaveChangesAsync();
        var avisos = await contexto.EventosIntegracion.AsNoTracking()
            .Where(e => e.AgregadoId == contrato.Id && e.Tipo == RecalcularCumplimientoInbound.TipoPorVeredicto)
            .OrderBy(e => e.OcurridoEnUtc).Select(e => e.Id).ToListAsync();
        avisos.Should().HaveCount(2);
        // El nombre estable de SuscriptorCumplimientoInbound, con el que el despachador guarda su marca.
        const string suscriptor = "Inbound.EstadoCumplimiento";
        var procesadoElLunes = DiaDeNegocio.InicioEnUtc(lunes).AddHours(7);
        var procesadoPorOtro = DiaDeNegocio.InicioEnUtc(domingo).AddHours(12);
        // La marca del otro suscriptor se graba antes, para que una lectura sin filtro por suscriptor la encuentre primero.
        contexto.ProcesamientosEventoBandejaSalida.Add(ProcesamientoEventoBandejaSalida.Registrar(avisos[0], "Otro.Suscriptor", procesadoPorOtro));
        contexto.ProcesamientosEventoBandejaSalida.Add(ProcesamientoEventoBandejaSalida.Registrar(avisos[1], "Otro.Suscriptor", procesadoPorOtro));
        await contexto.SaveChangesAsync();
        contexto.ProcesamientosEventoBandejaSalida.Add(ProcesamientoEventoBandejaSalida.Registrar(avisos[0], suscriptor, procesadoElLunes));
        await contexto.SaveChangesAsync();

        var leidos = await ((IEstadoCumplimientoInboundContext)contexto)
            .LeerAvisosDeVeredictoAsync(contrato.Id, suscriptor, CancellationToken.None);

        leidos.Select(a => a.EventoId).Should().BeEquivalentTo(avisos);
        leidos.Single(a => a.EventoId == avisos[0]).ProcesadoEnUtc.Should().Be(procesadoElLunes,
            "es la marca de este suscriptor, no el registro del aviso ni la del otro");
        leidos.Single(a => a.EventoId == avisos[1]).ProcesadoEnUtc.Should().BeNull("solo lo procesó otro suscriptor");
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
        var pendientes = await contexto.EventosIntegracion.AsNoTracking()
            .Where(e => e.Estado == EstadoEventoBandejaSalida.Pendiente).ToListAsync();
        pendientes.Should().HaveCount(await contexto.EvidenciasInbound.CountAsync()).And.OnlyContain(e =>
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

        var evento = (await contexto.EventosIntegracion.AsNoTracking()
            .Where(e => e.Tipo == RecalcularCumplimientoInbound.TipoEstable).ToListAsync()).Should().ContainSingle().Which;
        evento.AgregadoId.Should().Be(contrato.Id);
        evento.ClaveIdempotencia.Should().Be($"dia:{diaSiguiente.DayNumber}:{contrato.Id:N}");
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

    [Fact]
    public async Task Una_renovacion_confirmada_el_martes_no_recupera_el_apto_del_domingo_para_el_lunes_cerrado()
    {
        var hoy = DiaDeNegocio.Hoy();
        var domingo = hoy.AddDays((7 - (int)hoy.DayOfWeek) % 7);
        var lunes = domingo.AddDays(1);
        var martes = lunes.AddDays(1);
        var medianoche = DiaDeNegocio.InicioEnUtc(martes);
        var reloj = new Reloj(domingo);
        var tce = new Tenant("Tenant TCE de renovación");
        var tec = new Tenant("Tenant TEC de renovación");
        using var actor = AmbitoActorAuditoria.EstablecerSistema();
        await using var arnes = await CrearArnesAsync(reloj, tce, tec);
        using var tenant = AmbitoTenantExplicito.Establecer(tce.Id);
        using var lectura = arnes.Servicios.CreateScope();
        var contexto = lectura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var (contrato, tipos) = await SembrarAsync(contexto, tec.Id, domingo, reloj, fechaFin: domingo);
        var despachador = arnes.Servicios.GetRequiredService<DespachadorBandejaSalida>();
        await despachador.DespacharTenantAsync(tce.Id, CancellationToken.None);
        var handler = new ObtenerCumplimientoInboundAFechaQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInboundQuePermite(), reloj);
        var consulta = new ObtenerCumplimientoInboundAFechaQuery(contrato.Id, contrato.Participaciones.Single().Id,
            null, tipos[0].Id, lunes);
        var apto = new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, domingo);
        (await handler.Handle(consulta with { Fecha = domingo }, CancellationToken.None)).Should().Be(apto);

        // Sin pasada diaria ni baja. Inspección lee en otra conexión mientras la renovación sigue sin confirmar.
        using var escritura = arnes.Servicios.CreateScope();
        var escritor = escritura.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var renovar = new RenovarContratoAccesoCommandHandler(new ContratoAccesoRepository(escritor),
            new AlcanceDatosServiceFalso(), escritor, new CurrentUserServiceFalso(Guid.NewGuid()), reloj,
            new AutorizacionInboundQuePermite());
        var resultado = await new TransaccionDeComando(escritor).EjecutarAsync(async ct =>
        {
            reloj.FijarInstante(medianoche.AddMinutes(-1));
            var guardado = await renovar.Handle(new(contrato.Id, martes.AddDays(30), contrato.Version), ct);
            guardado.EsExitoso.Should().BeTrue();
            reloj.FijarInstante(medianoche.AddMinutes(1));
            (await handler.Handle(consulta, ct)).Should().BeNull();
            return guardado;
        });
        resultado.EsExitoso.Should().BeTrue();
        var cambio = await contexto.HistorialVigenciaContratos.AsNoTracking().SingleAsync(c => c.ContratoAccesoId == contrato.Id);
        cambio.RegistradoEnUtc.Should().Be(medianoche.AddMinutes(-1));
        (await handler.Handle(consulta, CancellationToken.None)).Should().BeNull();
        (await handler.Handle(consulta with { Fecha = domingo }, CancellationToken.None)).Should().Be(apto);

        await PublicarPasadaAsync(arnes, despachador, tce.Id, martes);
        (await handler.Handle(consulta with { Fecha = martes }, CancellationToken.None)).Should()
            .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.NoApto, CausaNoAptitudInbound.Vencido, domingo));
        (await handler.Handle(consulta, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task Inspeccion_espera_la_confirmacion_del_recalculo_antes_de_leer_el_dia_cerrado()
    {
        var lunes = DiaDeNegocio.Hoy();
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

    [Fact]
    public async Task Dos_recalculos_del_mismo_contrato_se_serializan_y_se_despachan_sin_reintentos()
    {
        var hoy = DiaDeNegocio.Hoy();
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
        var eventos = await contexto.EventosIntegracion.AsNoTracking().ToListAsync();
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

        eventos = await contexto.EventosIntegracion.AsNoTracking().ToListAsync();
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
    public async Task El_historial_solo_admite_insercion_y_el_borrado_excepcional_del_superusuario()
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
        const string actualizar = """UPDATE "CambiosCumplimientoInbound" SET "Revision" = "Revision" + 1""";
        const string borrar = """DELETE FROM "CambiosCumplimientoInbound" """;
        const string mensaje = "CambiosCumplimientoInbound es de solo inserción";
        var filas = await contexto.CambiosCumplimientoInbound.CountAsync();
        filas.Should().Be(4);

        await using var propietario = new NpgsqlConnection(arnes.CadenaPropietario);
        await propietario.OpenAsync();
        await using var esSuper = new NpgsqlCommand("SELECT rolsuper FROM pg_roles WHERE rolname = current_user", propietario);
        (await esSuper.ExecuteScalarAsync()).Should().Be(true);

        foreach (var sentencia in new[] { actualizar, borrar })
            (await FalloAsync(() => contexto.Database.ExecuteSqlRawAsync(sentencia))).MessageText.Should().NotContain(mensaje);

        // El arnés usa una base aislada. El privilegio temporal hace que la aserción llegue al disparador.
        await EjecutarComoPropietarioAsync("""GRANT UPDATE, DELETE ON TABLE public."CambiosCumplimientoInbound" TO cae_app_runtime""");
        try
        {
            foreach (var sentencia in new[] { actualizar, borrar })
                (await FalloAsync(() => contexto.Database.ExecuteSqlRawAsync(sentencia))).MessageText.Should().Contain(mensaje);
        }
        finally
        {
            await EjecutarComoPropietarioAsync("""REVOKE UPDATE, DELETE ON TABLE public."CambiosCumplimientoInbound" FROM cae_app_runtime""");
        }

        (await FalloAsync(() => EjecutarComoPropietarioAsync(actualizar))).MessageText.Should().Contain(mensaje);
        (await contexto.CambiosCumplimientoInbound.CountAsync()).Should().Be(filas);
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
        CaeManagerDbContext contexto, Guid tec, DateOnly hoy, Reloj reloj, DateOnly? fechaFin = null, bool conEvidencias = true)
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
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), fechaFin, null);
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
            tipo.RevelaSalud ? null : new EvidenciaInbound.ArchivoCopiado($"{Guid.NewGuid():N}/copia.pdf", new string('a', 64)),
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
