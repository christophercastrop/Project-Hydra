using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Domain.Comercial;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Arranque;

public class AccesoFisicoDemoSeederTests : IAsyncLifetime
{
    // Cada caso modifica el lote, así que necesita su propia base.
    private readonly InboundDemoSeederFixture _lote = new();

    public Task InitializeAsync() => _lote.InitializeAsync();
    public Task DisposeAsync() => _lote.DisposeAsync();

    public enum Cambio { CierreHoy, RetiradaHoy, BajaLineaInbound }

    [Theory]
    [InlineData(Cambio.CierreHoy, "*contrato de acceso no está activo y vigente*")]
    [InlineData(Cambio.RetiradaHoy, "*participación vigente vinculada*")]
    [InlineData(Cambio.BajaLineaInbound, "*línea Inbound vigente*")]
    public async Task Sin_lectura_en_el_Tenant_TCE_no_crea_porteria_evidencias_ni_credencial(Cambio cambio, string mensaje)
    {
        using var ambito = _lote.Arnes.Servicios.CreateScope();
        var servicios = ambito.ServiceProvider;
        var db = servicios.GetRequiredService<CaeManagerDbContext>();
        var tceId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantTce).Select(t => t.Id).SingleAsync();
        var tecId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
        var hoy = DiaDeNegocio.Hoy();
        Guid contratoId, centroId;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            var contrato = await db.ContratosAcceso.Include(c => c.Participaciones)
                .SingleAsync(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo && c.TenantContratistaId == tecId);
            (contratoId, centroId) = (contrato.Id, contrato.CentroId);
            if (cambio == Cambio.BajaLineaInbound)
            {
                // La baja del Producto Contratado corresponde a la plataforma.
                await using var bootstrap = servicios.GetRequiredService<FabricaContextoDeBootstrap>().Crear();
                var linea = await bootstrap.ProductosContratados.SingleAsync(p => p.TenantId == tceId
                    && p.Linea == LineaProductoContratado.Inbound && p.Estado == EstadoProductoContratado.Vigente);
                var ahora = DateTime.UtcNow;
                linea.Finalizar(ahora, ahora);
                await bootstrap.SaveChangesAsync();
            }
            else
            {
                if (cambio == Cambio.CierreHoy)
                {
                    contrato.Finalizar(hoy);
                    contrato.VigenteEn(hoy).Should().BeTrue("el día del cierre aún cuenta para la vigencia histórica");
                }
                else
                {
                    // El relevo sin vínculo mantiene la continuidad del contrato, pero no la lectura de Moncayo.
                    var relevo = await db.ContratosAcceso.Where(c => c.Notas == InboundDemoSeeder.Contratos.RiberaPendiente)
                        .Select(c => c.EmpresaContratistaId).SingleAsync();
                    contrato.AnadirParticipacion(relevo, hoy);
                    await db.SaveChangesAsync();
                    var gestora = await db.Users.Where(u => u.Email == InboundDemoSeeder.EmailGestoraTce).Select(u => u.Id).SingleAsync();
                    contrato.RetirarParticipacion(contrato.EmpresaContratistaId, hoy, gestora, DateTime.UtcNow);
                }
                await db.SaveChangesAsync();
            }
            db.ChangeTracker.Clear();
        }

        using (AmbitoTenantExplicito.Establecer(tecId))
        {
            var dni = DatosPruebaSeeder.GenerarDniValido(63_100_000);
            var trabajador = await db.Trabajadores.Where(t => t.Dni == dni).Select(t => t.Id).SingleAsync();
            var conLectura = await CredencialesDemoInboundAdministrativa.TrabajadoresConLecturaAsync(
                db, tceId, contratoId, centroId, CancellationToken.None);
            conLectura.Should().Contain(trabajador, "el Trabajador aún cumple todas las guardas previas del Tenant TEC");
        }

        var error = await Record.ExceptionAsync(() => SembrarAsync(servicios));
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            (await db.CredencialesAcceso.AnyAsync()).Should().BeFalse();
            (await db.EvidenciasInbound.AnyAsync()).Should().BeFalse();
            (await db.Users.AnyAsync(u => u.Email == AccesoFisicoDemoSeeder.EmailPorteriaTce)).Should().BeFalse();
        }
        error.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Match(mensaje);
    }

    // Mutaciones S01: reinsertar originales, ignorar rechazos, omitir el contrato o corregir siempre el certificado.
    [Theory]
    [InlineData(null, false)]
    [InlineData(EstadoEvidenciaInbound.Aceptada, false)]
    [InlineData(EstadoEvidenciaInbound.Rechazada, false)]
    [InlineData(EstadoEvidenciaInbound.Aceptada, true)]
    public async Task Completa_solo_las_evidencias_ausentes_y_respeta_la_decision_y_el_original(
        EstadoEvidenciaInbound? previa, bool enOtroContrato)
    {
        const string tipo = "Certificado de estar al corriente con la Seguridad Social";
        using var ambito = _lote.Arnes.Servicios.CreateScope();
        var servicios = ambito.ServiceProvider;
        var db = servicios.GetRequiredService<CaeManagerDbContext>();
        var tceId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantTce).Select(t => t.Id).SingleAsync();
        var tecId = await db.Tenants.Where(t => t.Nombre == InboundDemoSeeder.NombreTenantMoncayo).Select(t => t.Id).SingleAsync();
        Documento original;
        using (AmbitoTenantExplicito.Establecer(tecId))
        {
            var tipoId = await db.TiposDocumento.Where(t => t.Nombre == tipo).Select(t => t.Id).SingleAsync();
            original = await db.Documentos.AsNoTracking().SingleAsync(d => d.TipoDocumentoId == tipoId && d.EmpresaId != null);
        }

        Guid contratoId;
        EvidenciaInbound? manual = null;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            contratoId = await db.ContratosAcceso.Where(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoActivo)
                .Select(c => c.Id).SingleAsync();
            if (previa != null)
            {
                var gestora = await db.Users.Where(u => u.Email == InboundDemoSeeder.EmailGestoraTce).Select(u => u.Id).SingleAsync();
                var tipoId = await db.TiposDocumento.Where(t => t.Nombre == tipo).Select(t => t.Id).SingleAsync();
                var contratoManual = enOtroContrato
                    ? await db.ContratosAcceso.Where(c => c.Notas == InboundDemoSeeder.Contratos.MoncayoFinalizado)
                        .Select(c => c.Id).SingleAsync()
                    : contratoId;
                manual = EvidenciaInbound.Registrar(new(contratoManual, tecId, original.Id, contratoManual), tipoId,
                    new(null, InboundDemoSeeder.Moncayo, InboundDemoSeeder.CifDeTec(0)), original.FechaEmision, original.FechaVencimiento,
                    false, null, new("manual.pdf", new string('b', EvidenciaInbound.LongitudHuellaSha256)), gestora, DateTime.UtcNow);
                db.EvidenciasInbound.Add(manual);
                // La del contrato finalizado es histórica: se aceptó cuando aún se leía. Solo su alta prescinde de la procedencia.
                if (enOtroContrato)
                    await ProcedenciaAlAceptarAsync("DISABLE");
                await db.SaveChangesAsync();
                if (enOtroContrato)
                    await ProcedenciaAlAceptarAsync("ENABLE");
                if (previa == EstadoEvidenciaInbound.Rechazada)
                {
                    manual.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "Copia ilegible", gestora, DateTime.UtcNow);
                    await db.SaveChangesAsync();
                }
                db.ChangeTracker.Clear();
            }
        }

        await SembrarAsync(servicios);
        await SembrarAsync(servicios);

        var conservarOriginal = manual != null && !enOtroContrato;
        using (AmbitoTenantExplicito.Establecer(tceId))
        {
            var evidencias = await db.EvidenciasInbound.AsNoTracking().Where(e => e.ContratoAccesoId == contratoId).ToListAsync();
            evidencias.Should().HaveCount(4).And.OnlyHaveUniqueItems(e => e.DocumentoOrigenId);
            evidencias.Should().OnlyContain(e => e.TenantOrigenId == tecId && e.AutorizacionId == contratoId);
            var aptitud = evidencias.Single(e => e.SoloConclusionAptitud);
            aptitud.ConclusionAptitud.Should().Be(ConclusionAptitud.Apto);
            foreach (var sembrada in evidencias.Where(e => e.Id != manual?.Id))
            {
                // La pantalla abre la copia y coteja su huella: una ruta de relleno dejaría la demo sin certificado.
                await using var copia = await servicios.GetRequiredService<IFileStorageService>().AbrirAsync(sembrada.ArchivoUrl!);
                using var contenido = new MemoryStream();
                await copia.CopyToAsync(contenido);
                contenido.ToArray().AsSpan().StartsWith("%PDF"u8).Should().BeTrue();
                Convert.ToHexString(SHA256.HashData(contenido.ToArray())).ToLowerInvariant().Should().Be(sembrada.HuellaSha256);
            }
            var certificado = evidencias.Single(e => e.DocumentoOrigenId == original.Id);
            if (manual != null)
            {
                var conservada = await db.EvidenciasInbound.AsNoTracking().SingleAsync(e => e.Id == manual.Id);
                conservada.Estado.Should().Be(manual.Estado);
                conservada.ArchivoUrl.Should().Be("manual.pdf");
                conservada.MotivoRechazo.Should().Be(manual.MotivoRechazo);
                conservada.ContratoAccesoId.Should().Be(manual.ContratoAccesoId);
            }
            if (!conservarOriginal)
            {
                certificado.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
                certificado.FechaVencimiento.Should().Be(certificado.FechaEmision.AddMonths(1));
            }
            (await db.CredencialesAcceso.CountAsync(c => c.TenantOrigenId == tecId)).Should().Be(1);
            (await db.UsuariosControlAccesoCentro.CountAsync()).Should().Be(1);
        }
        using (AmbitoTenantExplicito.Establecer(tecId))
        {
            (await db.TiposDocumento.AsNoTracking().SingleAsync(t => t.Nombre == "Certificado de aptitud médica"))
                .SoloConclusionAptitud.Should().BeTrue("el tipo inicial nace legible para el Tenant TCE autorizado");
            var actual = await db.Documentos.AsNoTracking().SingleAsync(d => d.Id == original.Id);
            if (conservarOriginal)
                (actual.FechaEmision, actual.FechaVencimiento).Should().Be((original.FechaEmision, original.FechaVencimiento));
            else
                actual.FechaVencimiento.Should().BeAfter(DiaDeNegocio.Hoy());
        }
    }

    private Task SembrarAsync(IServiceProvider servicios)
    {
        var configuracion = new ConfigurationBuilder().AddConfiguration(_lote.Configuracion)
            .AddInMemoryCollection(new Dictionary<string, string?> { [AccesoFisicoDemoSeeder.ClaveConfiguracion] = "true" })
            .Build();
        return AccesoFisicoDemoSeeder.SeedAsync(servicios.GetRequiredService<CaeManagerDbContext>(),
            servicios.GetRequiredService<UserManager<ApplicationUser>>(), servicios.GetRequiredService<IFileStorageService>(),
            configuracion, EntornoDePrueba.Desarrollo, NullLogger.Instance);
    }

    private async Task ProcedenciaAlAceptarAsync(string accion)
    {
        await using var conexion = new NpgsqlConnection(_lote.Arnes.CadenaPropietario);
        await conexion.OpenAsync();
        await using var orden = new NpgsqlCommand(
            $"""ALTER TABLE public."EvidenciasInbound" {accion} TRIGGER enlazar_evidencia_anterior""", conexion);
        await orden.ExecuteNonQueryAsync();
    }
}
