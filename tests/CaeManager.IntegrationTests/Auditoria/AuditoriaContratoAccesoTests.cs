using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActualizarContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnadirParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.AnularParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.RetirarParticipacionContratoAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerContratoAccesoPorId;
using CaeManager.Application.Plataforma;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Inbound;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Auditoria;

/// <summary>
/// Plan backend Inbound § 7 (tarjeta 45): Renovar, Fijar condiciones, Cancelar y Finalizar un Contrato de acceso Inbound
/// dejan su acción de negocio en la fila de auditoría, la escribe el <see cref="AuditoriaInterceptor"/> a petición del
/// contrato (<see cref="IAccionAuditoriaPropia"/>), cabe en la columna y no sobrevive al guardado: una edición posterior
/// de la misma instancia vuelve a ser «Modificado».
/// </summary>
public class AuditoriaContratoAccesoTests : IAsyncLifetime
{
    private readonly string _cadenaConexion = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _usuario = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var contexto = CrearContexto();
        await contexto.Database.MigrateAsync();
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadenaConexion);

    [Fact]
    public async Task Cada_accion_de_negocio_deja_su_fila_y_una_edicion_posterior_es_Modificado()
    {
        var hoy = DiaDeNegocio.Hoy();
        var (porEmpezar, empezado) = await SembrarContratosAsync(hoy);

        await using (var contexto = CrearContexto())
        {
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == porEmpezar);
            contrato.Renovar(hoy.AddDays(60), _usuario, DateTime.UtcNow);
            await contexto.SaveChangesAsync();

            // Misma instancia, otro guardado: ya no es una renovación.
            contrato.Actualizar(contrato.FechaFin, CambioNotasContrato.Fijar("Nota posterior"), _usuario, DateTime.UtcNow);
            await contexto.SaveChangesAsync();

            contrato.FijarCondiciones(new CondicionesContratoAcceso(TipoContratoAcceso.Obra, PropiaActividadContrato.Si, 2, 5, null, "Aforo"));
            await contexto.SaveChangesAsync();

            contrato.Cancelar(hoy, tieneActividad: false);
            await contexto.SaveChangesAsync();

            var otro = await contexto.ContratosAcceso.SingleAsync(c => c.Id == empezado);
            otro.Finalizar(hoy);
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto();
        var filas = await lectura.RegistrosAuditoria
            .Where(r => r.EntidadTipo == nameof(ContratoAcceso))
            .Select(r => new { r.EntidadId, r.Accion })
            .ToListAsync();

        var delPorEmpezar = filas.Where(f => f.EntidadId == porEmpezar).Select(f => f.Accion).ToList();
        delPorEmpezar.Should().ContainSingle(a => a == RegistroAuditoria.AccionRenovado);
        delPorEmpezar.Should().ContainSingle(a => a == RegistroAuditoria.AccionCondicionesFijadas);
        delPorEmpezar.Should().ContainSingle(a => a == RegistroAuditoria.AccionCancelado);
        delPorEmpezar.Count(a => a == "Modificado").Should().Be(1, "la edición de las notas tras renovar sigue siendo «Modificado»");
        filas.Where(f => f.EntidadId == empezado).Select(f => f.Accion)
            .Should().ContainSingle(a => a == RegistroAuditoria.AccionFinalizado);
    }

    [Theory]
    [InlineData("Creado", "Nota de alta", null)]
    [InlineData("Modificado", "Nota anterior", "Nota nueva")]
    [InlineData("Modificado", "Nota para borrar", null)]
    public async Task Crear_fijar_y_vaciar_notas_deja_el_campo_enmascarado_en_la_auditoria(
        string accion, string inicial, string? nueva)
    {
        var (_, id) = await SembrarContratosAsync(DiaDeNegocio.Hoy(), inicial);
        if (accion == "Modificado")
        {
            await using var contexto = CrearContexto();
            var contrato = await contexto.ContratosAcceso.SingleAsync(c => c.Id == id);
            contrato.Actualizar(contrato.FechaFin, CambioNotasContrato.Fijar(nueva), _usuario, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        await using var lectura = CrearContexto();
        var fila = await lectura.RegistrosAuditoria.SingleAsync(r =>
            r.EntidadTipo == nameof(ContratoAcceso) && r.EntidadId == id && r.Accion == accion);
        if (accion == "Creado") fila.DatosAntes.Should().BeNull();
        else fila.DatosAntes.Should().NotBeNull();
        fila.DatosDespues.Should().NotBeNull();
        foreach (var datos in new[] { fila.DatosAntes, fila.DatosDespues }.OfType<string>())
        {
            datos.Should().NotContain(inicial);
            if (nueva is not null) datos.Should().NotContain(nueva);
            using var json = JsonDocument.Parse(datos);
            json.RootElement.GetProperty(nameof(ContratoAcceso.Notas)).GetString().Should().Be("***");
        }
    }

    [Fact]
    public async Task Editar_el_fin_con_notas_ocultas_las_conserva_sin_copiarlas_a_la_auditoria()
    {
        var hoy = DiaDeNegocio.Hoy();
        const string nota = "Nota interna del contrato";
        var (_, id) = await SembrarContratosAsync(hoy, nota);
        var usuario = new CurrentUserServiceFalso(_usuario, rol: null, papel: PapelActivo.TenantDeOrigen);
        var politica = new PoliticaNotaInterna(usuario, new SesionPrivilegiadaAusente(), new TenantActualAmbiental { TenantId = _tenant });
        var alcance = new AlcanceDatosServiceFalso();
        var autorizacion = new AutorizacionInboundQuePermite();
        var fin = hoy.AddDays(20);

        await using var pantalla = CrearContexto();
        var vista = await new ObtenerContratoAccesoPorIdQueryHandler(pantalla, alcance, politica, autorizacion)
            .Handle(new(id), CancellationToken.None);
        vista!.NotasVisibles.Should().BeFalse();
        vista.Notas.Should().BeNull();

        await using var escritura = CrearContexto();
        var handler = new ActualizarContratoAccesoCommandHandler(new ContratoAccesoRepository(escritura), alcance,
            escritura, usuario, TimeProvider.System, autorizacion, new PoliticaEnTransaccion(politica, escritura),
            new TransaccionDeComando(escritura), new InvalidadorAlcanceInerte(), escritura, new TenantActualAmbiental { TenantId = _tenant });
        var rechazo = await handler.Handle(new(id, fin, CambioNotasContrato.Fijar(null), vista.Version), CancellationToken.None);
        rechazo.Error.Codigo.Should().Be("ContratoAcceso.NotasNoVisibles");
        var guardado = await handler.Handle(new(id, fin, CambioNotasContrato.Conservar, vista.Version), CancellationToken.None);
        guardado.EsExitoso.Should().BeTrue();

        await using var lectura = CrearContexto();
        var contrato = await lectura.ContratosAcceso.SingleAsync(c => c.Id == id);
        contrato.FechaFin.Should().Be(fin);
        contrato.Notas.Should().Be(nota);
        contrato.Version.Should().NotBe(vista.Version);
        var cambio = await lectura.RegistrosAuditoria.SingleAsync(r =>
            r.EntidadTipo == nameof(ContratoAcceso) && r.EntidadId == id && r.Accion == "Modificado");
        foreach (var datos in new[] { cambio.DatosAntes!, cambio.DatosDespues! })
        {
            datos.Should().Contain(nameof(ContratoAcceso.FechaFin)).And.NotContain(nameof(ContratoAcceso.Notas)).And.NotContain(nota);
        }
    }

    private sealed class PoliticaEnTransaccion(IPoliticaNotaInterna politica, CaeManagerDbContext db) : IPoliticaNotaInterna
    {
        public Task<bool> PuedeLeerAsync(CancellationToken cancellationToken = default)
        {
            db.Database.CurrentTransaction.Should().NotBeNull();
            return politica.PuedeLeerAsync(cancellationToken);
        }

        public Task<bool> TieneAccesoTotalAlTenantAsync(CancellationToken cancellationToken = default) =>
            politica.TieneAccesoTotalAlTenantAsync(cancellationToken);
    }

    [Fact]
    public async Task Los_comandos_de_participacion_guardan_el_alta_y_las_salidas_con_su_auditoria()
    {
        var hoy = DiaDeNegocio.Hoy();
        var (_, contratoId) = await SembrarContratosAsync(hoy);
        var contratistaIniciada = Empresa.CrearComoContraparte("Empresa contratista que se retira", "B10380228");
        var contratistaFutura = Empresa.CrearComoContraparte("Empresa contratista que se anula", "B10380236");
        var alcance = new AlcanceDatosServiceFalso();
        var usuario = new CurrentUserServiceFalso(_usuario, papel: PapelActivo.TenantDeOrigen);
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var autorizacion = new AutorizacionInboundQuePermite();
        var reloj = new RelojFijo(new DateTimeOffset(hoy.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc)));
        Guid retiradaId;
        Guid anuladaId;
        await using (var contexto = CrearContexto())
        {
            contexto.Empresas.AddRange(contratistaIniciada, contratistaFutura);
            await contexto.SaveChangesAsync();
            var handler = new AnadirParticipacionContratoAccesoCommandHandler(
                new ContratoAccesoRepository(contexto), contexto, contexto, alcance, usuario, tenantActual, contexto, autorizacion, TimeProvider.System);

            var versiones = contexto.ContratosAcceso.Where(c => c.Id == contratoId).Select(c => c.Version);
            var iniciada = await handler.Handle(new(contratoId, contratistaIniciada.Id, hoy.AddDays(-1), await versiones.SingleAsync()), CancellationToken.None);
            iniciada.EsExitoso.Should().BeTrue();
            retiradaId = iniciada.Valor;
            var futura = await handler.Handle(new(contratoId, contratistaFutura.Id, hoy.AddDays(1), await versiones.SingleAsync()), CancellationToken.None);
            futura.EsExitoso.Should().BeTrue();
            anuladaId = futura.Valor;
        }
        await using (var contexto = CrearContexto())
        {
            var handler = new RetirarParticipacionContratoAccesoCommandHandler(
                new ContratoAccesoRepository(contexto), alcance, contexto, usuario, tenantActual, reloj, autorizacion,
                new TransaccionDeComando(contexto), new InvalidadorAlcanceInerte(), contexto);

            var version = await contexto.ContratosAcceso.Where(c => c.Id == contratoId).Select(c => c.Version).SingleAsync();
            (await handler.Handle(new(contratoId, retiradaId, hoy, version), CancellationToken.None)).EsExitoso.Should().BeTrue();
        }
        await using (var contexto = CrearContexto())
        {
            var handler = new AnularParticipacionContratoAccesoCommandHandler(
                new ContratoAccesoRepository(contexto), alcance, contexto, usuario, tenantActual, reloj, autorizacion,
                new TransaccionDeComando(contexto), new InvalidadorAlcanceInerte(), contexto);

            var version = await contexto.ContratosAcceso.Where(c => c.Id == contratoId).Select(c => c.Version).SingleAsync();
            (await handler.Handle(new(contratoId, anuladaId, version), CancellationToken.None)).EsExitoso.Should().BeTrue();
        }

        await using var lectura = CrearContexto();
        var filas = await lectura.RegistrosAuditoria
            .Where(r => r.EntidadTipo == nameof(ParticipacionContratoAcceso) && (r.EntidadId == retiradaId || r.EntidadId == anuladaId))
            .ToListAsync();
        filas.Should().HaveCount(4).And.OnlyContain(r => r.UsuarioId == _usuario && r.ActorRealUsuarioId == _usuario);

        foreach (var (id, estado) in new[]
                 {
                     (retiradaId, EstadoParticipacionContrato.Retirada),
                     (anuladaId, EstadoParticipacionContrato.Anulada)
                 })
        {
            filas.Should().ContainSingle(r => r.EntidadId == id && r.Accion == "Creado");
            var cambio = filas.Should().ContainSingle(r => r.EntidadId == id && r.Accion == "Modificado").Which;
            using var antes = JsonDocument.Parse(cambio.DatosAntes!);
            using var despues = JsonDocument.Parse(cambio.DatosDespues!);
            antes.RootElement.GetProperty(nameof(ParticipacionContratoAcceso.Estado)).GetInt32().Should().Be((int)EstadoParticipacionContrato.Activa);
            despues.RootElement.GetProperty(nameof(ParticipacionContratoAcceso.Estado)).GetInt32().Should().Be((int)estado);
        }
    }

    private sealed class RelojFijo(DateTimeOffset ahora) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => ahora;
    }

    private async Task<(Guid PorEmpezar, Guid Empezado)> SembrarContratosAsync(DateOnly hoy, string? notas = null)
    {
        await using var contexto = CrearContexto();
        var cliente = Empresa.CrearComoCliente("Cliente empresarial auditado", "B12345674", esCritico: false, notas: null, ejecutivoUsuarioId: null);
        var contratista = new Empresa("Empresa contratista auditada", "B10380202");
        var centro = new Centro(cliente.Id, cliente.Id, "Centro de trabajo auditado");
        contexto.Empresas.AddRange(cliente, contratista);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();

        var porEmpezar = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(10), hoy.AddDays(40), null);
        var empezado = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, hoy.AddDays(-10), null, notas);
        contexto.ContratosAcceso.AddRange(porEmpezar, empezado);
        await contexto.SaveChangesAsync();
        return (porEmpezar.Id, empezado.Id);
    }

    private CaeManagerDbContext CrearContexto()
    {
        var tenantActual = new TenantActualAmbiental { TenantId = _tenant };
        var options = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(_cadenaConexion, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(
                new AuditoriaInterceptor(new ActorAuditoriaFalso(ActorAuditoria.Normal(_usuario))),
                new TenantSelladoInterceptor(tenantActual), new ConcurrenciaOptimistaInterceptor())
            .Options;

        return new CaeManagerDbContext(options, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class ActorAuditoriaFalso(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);

        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }
}
