using CaeManager.Application.Inbound.ContratosAcceso.AptosHoy;
using CaeManager.Application.Inbound.ContratosAcceso.Cumplimiento;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Cumplimiento;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Inbound;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Migraciones;

public sealed class AnadeVigenciasCumplimientoInboundTests : IAsyncLifetime
{
    private const string Anterior = "20261212100000_AnadeContactoContratoAcceso";
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tce = new("Tenant TCE");
    private readonly DateOnly _hoy = DiaDeNegocio.Hoy();

    public Task InitializeAsync() => BaseDatosPostgresDePruebas.MigrarAsync(_cadena);

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Up_Down_Up_reconstruye_la_foto_de_los_contratos_sin_duplicar_las_bajas()
    {
        await using var db = Contexto();
        var (cerrado, conRetirada) = await CrearContratosAsync(db);
        var cierre = _hoy.AddDays(-4);
        var retirada = _hoy.AddDays(-6);
        cerrado.Finalizar(cierre, _hoy);
        var participacion = conRetirada.Participaciones.Single();
        conRetirada.AnadirParticipacion(cerrado.EmpresaContratistaId, conRetirada.FechaInicio);
        conRetirada.RetirarParticipacionPorId(participacion.Id, retirada, Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(_hoy));
        var delCierre = RegistrarApto(cerrado);
        var deRetirada = RegistrarApto(conRetirada);
        // La proyección ya está vacía, pero el escritor anterior no guardó la baja.
        deRetirada.Aplicar(null, null, null, retirada);
        var sinHistorial = new EstadoCumplimientoInbound(conRetirada.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.Empty, Guid.NewGuid());
        db.EstadosCumplimientoInbound.Add(sinHistorial);
        var salud = new EstadoCumplimientoInbound(cerrado.Id, delCierre.ParticipacionId, cerrado.EmpresaContratistaId,
            Guid.NewGuid(), Guid.NewGuid());
        // Había una observación anterior a la protección. No debe originar otra fila.
        var anteriorSalud = salud.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, cerrado.FechaInicio)!;
        db.EstadosCumplimientoInbound.Add(salud);
        db.CambiosCumplimientoInbound.Add(anteriorSalud);
        await db.SaveChangesAsync();

        var migrador = db.GetService<IMigrator>();
        await migrador.MigrateAsync(Anterior);
        // Ambos estados de salud se guardan como Apto en el esquema anterior, con las bajas aún sin procesar.
        salud.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, cierre, revelaSalud: true);
        var saludRetirada = new EstadoCumplimientoInbound(conRetirada.Id, participacion.Id, participacion.EmpresaContratistaId,
            Guid.NewGuid(), Guid.NewGuid());
        saludRetirada.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, conRetirada.FechaInicio, revelaSalud: true);
        db.EstadosCumplimientoInbound.Add(saludRetirada);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await migrador.MigrateAsync();
        await ComprobarAsync();
        await migrador.MigrateAsync(Anterior);
        await migrador.MigrateAsync();
        await ComprobarAsync();

        EstadoCumplimientoInbound RegistrarApto(ContratoAcceso contrato)
        {
            var inicial = contrato.Participaciones.Single(p => p.EmpresaContratistaId == contrato.EmpresaContratistaId);
            var estado = new EstadoCumplimientoInbound(contrato.Id, inicial.Id, inicial.EmpresaContratistaId, Guid.Empty, Guid.NewGuid());
            db.EstadosCumplimientoInbound.Add(estado);
            db.CambiosCumplimientoInbound.Add(estado.Aplicar(nameof(EstadoAptitudInbound.Apto), null, null, contrato.FechaInicio)!);
            return estado;
        }

        async Task ComprobarAsync()
        {
            var vigencias = await db.VigenciasCumplimientoInbound.AsNoTracking().ToListAsync();
            vigencias.Should().HaveCount(2);
            foreach (var contrato in new[] { cerrado, conRetirada })
            {
                var foto = vigencias.Single(v => v.ContratoAccesoId == contrato.Id);
                foto.Revision.Should().Be(1);
                foto.FechaEfecto.Should().Be(contrato.FechaInicio);
                foto.InicioCobertura.Should().Be(contrato.FechaInicio);
                foto.FechaFin.Should().Be(contrato.FechaFin);
            }

            var cambios = await db.CambiosCumplimientoInbound.AsNoTracking().ToListAsync();
            cambios.Should().HaveCount(6);
            cambios.Single(c => c.EstadoCumplimientoId == sinHistorial.Id && c.Estado == null).FechaEfecto.Should().Be(retirada);
            cambios.Single(c => c.EstadoCumplimientoId == salud.Id).Id.Should().Be(anteriorSalud.Id);
            cambios.Should().NotContain(c => c.EstadoCumplimientoId == saludRetirada.Id);
            var consulta = new ObtenerCumplimientoInboundAFechaQueryHandler(db, db, new AlcanceDatosServiceFalso(),
                new AutorizacionInboundQuePermite(), TimeProvider.System);
            foreach (var protegido in new[] { salud, saludRetirada })
            {
                var pregunta = new ObtenerCumplimientoInboundAFechaQuery(protegido.ContratoAccesoId, protegido.ParticipacionId,
                    protegido.TrabajadorOrigenId, protegido.TipoDocumentoId, _hoy);
                (await consulta.Handle(pregunta, CancellationToken.None)).Should().BeNull();
                var actual = await db.EstadosCumplimientoInbound.AsNoTracking().SingleAsync(e => e.Id == protegido.Id);
                actual.SoloEstadoActual.Should().BeTrue();
                actual.Estado.Should().BeNull();
                actual.Revision.Should().Be(protegido.Revision + 1);
            }
            foreach (var (estado, fecha, revision) in new[] { (delCierre, cierre.AddDays(1), 2), (deRetirada, retirada, 3) })
            {
                var baja = cambios.Single(c => c.EstadoCumplimientoId == estado.Id && c.Estado == null);
                baja.FechaEfecto.Should().Be(fecha);
                baja.Revision.Should().Be(revision);
                var actual = await db.EstadosCumplimientoInbound.AsNoTracking().SingleAsync(e => e.Id == estado.Id);
                actual.Estado.Should().BeNull();
                actual.Revision.Should().Be(revision);
                var pregunta = new ObtenerCumplimientoInboundAFechaQuery(estado.ContratoAccesoId, estado.ParticipacionId,
                    null, estado.TipoDocumentoId, fecha.AddDays(-1));
                (await consulta.Handle(pregunta, CancellationToken.None)).Should()
                    .Be(new CumplimientoInboundAFechaDto(EstadoAptitudInbound.Apto, null, null));
                (await consulta.Handle(pregunta with { Fecha = fecha }, CancellationToken.None)).Should().BeNull();
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Down_no_descarta_una_observacion_que_Up_no_podria_reproducir(bool primeraTardia)
    {
        await using var db = Contexto();
        var (contrato, _) = await CrearContratosAsync(db);
        var primera = VigenciaCumplimientoInbound.Observar(contrato, primeraTardia ? _hoy : contrato.FechaInicio, null, null)!;
        db.VigenciasCumplimientoInbound.Add(primera);
        if (!primeraTardia)
        {
            contrato.Actualizar(_hoy.AddDays(5), CambioNotasContrato.Conservar, Guid.NewGuid(), DiaDeNegocio.InicioEnUtc(_hoy));
            db.VigenciasCumplimientoInbound.Add(VigenciaCumplimientoInbound.Observar(contrato, _hoy, primera, null)!);
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var migrador = db.GetService<IMigrator>();
        var fallo = await FluentActions.Awaiting(() => migrador.MigrateAsync(Anterior)).Should().ThrowAsync<PostgresException>();
        fallo.Which.MessageText.Should().Contain("historial de vigencias de cumplimiento Inbound");
        (await db.VigenciasCumplimientoInbound.CountAsync()).Should().Be(primeraTardia ? 1 : 2);
    }

    private async Task<(ContratoAcceso, ContratoAcceso)> CrearContratosAsync(CaeManagerDbContext db)
    {
        var tec = new Tenant("Tenant TEC");
        db.Tenants.AddRange(_tce, tec);
        var cliente = Empresa.CrearComoCliente("Cliente empresarial", "B10380186", false, null, null);
        var primera = new Empresa("Primera Empresa contratista", "B10380194");
        var segunda = new Empresa("Segunda Empresa contratista", "B10380210");
        db.Empresas.AddRange(cliente, primera, segunda);
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo");
        db.Centros.Add(centro);
        // La prueba baja a un esquema anterior a ViaDeAltaCentro.
        db.Entry(centro).Property(c => c.ViaAlta).CurrentValue = null;
        await db.SaveChangesAsync();

        var inicio = _hoy.AddDays(-10);
        var a = ContratoAcceso.Crear(cliente.Id, centro.Id, primera.Id, inicio, null, null);
        var b = ContratoAcceso.Crear(cliente.Id, centro.Id, segunda.Id, inicio, _hoy.AddDays(10), null);
        a.VincularTenantContratista(tec.Id);
        b.VincularTenantContratista(tec.Id);
        db.ContratosAcceso.AddRange(a, b);
        await db.SaveChangesAsync();
        return (a, b);
    }

    private CaeManagerDbContext Contexto()
    {
        var tenant = new TenantActualAmbiental { TenantId = _tce.Id };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadena, n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenant))
            .Options;
        return new(opciones, new EphemeralDataProtectionProvider(), tenant);
    }
}
