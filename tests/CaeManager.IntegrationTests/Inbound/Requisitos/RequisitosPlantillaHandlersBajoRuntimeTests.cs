using CaeManager.Application.Common;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Requisitos;
using CaeManager.Application.Inbound.Requisitos.Commands.AnadirRequisitoAPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.CrearRequisitoPropio;
using CaeManager.Application.Inbound.Requisitos.Commands.EditarRequisitoPlantilla;
using CaeManager.Application.Inbound.Requisitos.Commands.RetirarRequisitoPlantilla;
using CaeManager.Application.Operaciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

public class RequisitosPlantillaHandlersBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    private static readonly AtributosRequisito Basicos = new(
        OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, "Vigente",
        DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec);

    [Fact]
    public async Task Una_plantilla_ajena_no_admite_alta_edicion_ni_retirada_de_requisitos()
    {
        var propia = await SembrarAsync(datos.X);
        var ajena = await SembrarAsync(datos.Y);

        await using var contexto = datos.Runtime(datos.X);
        var plantillas = new PlantillaRequisitosRepository(contexto);
        var tipos = new TipoDocumentoRepository(contexto);
        var cartera = new AlcanceDatosServiceFalso();
        var autorizacion = new AutorizacionInbound(datos.Administrador(datos.X));
        var anadir = new AnadirRequisitoAPlantillaCommandHandler(plantillas, tipos, contexto, cartera, contexto, autorizacion);
        var crear = new CrearRequisitoPropioCommandHandler(plantillas, tipos, cartera, contexto, autorizacion,
            new TransaccionDeComando(contexto), new InvalidadorAlcanceInerte());
        var editar = new EditarRequisitoPlantillaCommandHandler(plantillas, tipos, contexto, cartera, contexto, autorizacion, new(true));
        var retirar = new RetirarRequisitoPlantillaCommandHandler(plantillas, cartera, contexto, autorizacion);

        // Se conoce incluso la versión vigente de Y. El tipo para el alta existe y es utilizable en X.
        var alta = new AnadirRequisitoAPlantillaCommand(ajena.Id, propia.TipoDisponible, null, Basicos, ajena.Version);
        var nuevo = new CrearRequisitoPropioCommand(ajena.Id, "Permiso de trabajo", AmbitoAplicacion.Trabajador,
            null, null, Basicos, ajena.Version);
        var cambio = new EditarRequisitoPlantillaCommand(ajena.Id, ajena.Requisito,
            Basicos with { Criterio = "Firmado" }, ajena.Version);
        var baja = new RetirarRequisitoPlantillaCommand(ajena.Id, ajena.Requisito, ajena.Version);

        (await anadir.Handle(alta, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        (await crear.Handle(nuevo, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        (await crear.Handle(nuevo with { DeclaroOrdinario = true }, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        var declaracion = nuevo with { PlantillaId = propia.Id, Version = propia.Version, DeclaroOrdinario = true };
        (await crear.Handle(declaracion, default)).Error.Codigo.Should().Be("TipoDocumento.DeclaracionDenegada");
        (await editar.Handle(cambio, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        (await retirar.Handle(baja, default)).Error.Should().Be(PlantillaRequisitosErrores.NoEncontrada);
        contexto.ChangeTracker.HasChanges().Should().BeFalse();
        await ComprobarSinCambiosAsync(datos.X, propia);
        await ComprobarSinCambiosAsync(datos.Y, ajena);

        // Control positivo con los mismos handlers y la versión que deja cada escritura.
        var plantilla = await contexto.PlantillasRequisitos.SingleAsync();
        (await anadir.Handle(alta with { PlantillaId = propia.Id, Version = plantilla.Version }, default))
            .EsExitoso.Should().BeTrue();
        (await crear.Handle(nuevo with { PlantillaId = propia.Id, Version = plantilla.Version }, default))
            .EsExitoso.Should().BeTrue();
        (await editar.Handle(cambio with { PlantillaId = propia.Id, RequisitoId = propia.Requisito, Version = plantilla.Version }, default))
            .EsExitoso.Should().BeTrue();
        (await retirar.Handle(baja with { PlantillaId = propia.Id, RequisitoId = propia.Requisito, Version = plantilla.Version }, default))
            .EsExitoso.Should().BeTrue();
    }

    private sealed record Semilla(Guid Id, Guid Version, Guid Requisito, Guid TipoUsado, Guid TipoDisponible);

    private async Task<Semilla> SembrarAsync(Tenant tenant)
    {
        var centro = await datos.CrearCentroAsync(tenant, "B10380186", "Planta norte");
        await using var contexto = datos.Runtime(tenant);
        var usado = new TipoDocumento("Formación del puesto", null, false, 0, AmbitoAplicacion.Trabajador);
        var disponible = new TipoDocumento("Diploma", null, false, 0, AmbitoAplicacion.Trabajador);
        contexto.TiposDocumento.AddRange(usado, disponible);
        await contexto.SaveChangesAsync();
        var plantilla = PlantillaRequisitos.ParaCentro(centro);
        var requisito = plantilla.AnadirRequisito(usado, null, Basicos);
        contexto.PlantillasRequisitos.Add(plantilla);
        await contexto.SaveChangesAsync();
        return new(plantilla.Id, plantilla.Version, requisito.Id, usado.Id, disponible.Id);
    }

    private async Task ComprobarSinCambiosAsync(Tenant tenant, Semilla esperada)
    {
        await using var contexto = datos.Runtime(tenant);
        var plantilla = await contexto.PlantillasRequisitos.IgnoreQueryFilters().Include(p => p.Requisitos).SingleAsync();
        plantilla.Id.Should().Be(esperada.Id);
        plantilla.Version.Should().Be(esperada.Version);
        var requisito = plantilla.Requisitos.Should().ContainSingle().Which;
        requisito.Id.Should().Be(esperada.Requisito);
        requisito.Activo.Should().BeTrue();
        requisito.Criterio.Should().Be("Vigente");
        (await contexto.TiposDocumento.IgnoreQueryFilters().Select(t => t.Id).ToListAsync())
            .Should().BeEquivalentTo([esperada.TipoUsado, esperada.TipoDisponible]);
    }
}

public class AltaConCoberturaBajoRuntimeTests(DosTenantsTceFixture datos) : IClassFixture<DosTenantsTceFixture>
{
    private sealed class Reloj(DateTime inicio) : TimeProvider
    {
        public DateTime Ahora { get; set; } = inicio;
        public override DateTimeOffset GetUtcNow() => new(Ahora);
    }

    private sealed class CoberturaObservada(ICoberturaGestionInbound real, Func<Task> alDetectarGestor) : ICoberturaGestionInbound
    {
        public async Task<bool> HayGestorAsync(Guid propietarioTenantId, DateTime ahora, CancellationToken ct)
        {
            if (!await real.HayGestorAsync(propietarioTenantId, ahora, ct))
                return false;
            await alDetectarGestor();
            return true;
        }
    }

    [Fact]
    public async Task El_Administrador_del_Tenant_propietario_pierde_la_gestion_al_empezar_la_primera_cartera()
    {
        var inicio = DiaDeNegocio.InicioEnUtc(DiaDeNegocio.Hoy().AddDays(-1)).AddHours(1);
        var reloj = new Reloj(inicio.AddSeconds(-1));
        var gestor = await datos.CrearCuentaAsync(datos.X, Roles.GestorCae);
        var centro = await datos.CrearCentroAsync(datos.X, "B10380186", "Planta norte");
        var plantilla = PlantillaRequisitos.ParaCentro(centro);
        var operacion = AsignacionOperacion.Raiz(datos.X.Id, ServicioCae.Inbound, inicio.AddDays(-1), inicio);
        var cartera = AsignacionCartera.Interna(operacion, gestor, AmbitoAsignacion.Universal, inicio, null, inicio);
        await using (var siembra = datos.ParaComprobarReversion())
        {
            siembra.AsignacionesOperacion.Add(operacion);
            siembra.AsignacionesCartera.Add(cartera);
            siembra.PlantillasRequisitos.Add(plantilla);
            await siembra.SaveChangesAsync();
        }

        await using var contexto = datos.Runtime(datos.X);
        await using var otra = datos.Runtime(datos.X);
        await otra.Database.OpenConnectionAsync();
        var conexion = (NpgsqlConnection)otra.Database.GetDbConnection();
        // KEY SHARE es el bloqueo que pide la FK al añadir la primera Asignación de Cartera.
        var operacionRetenida = new SondaRetencionAlta(conexion, operacion.Id,
            """SELECT "Id" FROM public."AsignacionesOperacion" WHERE "Id" = @id FOR KEY SHARE NOWAIT""");
        var carteraRetenida = new SondaRetencionAlta(conexion, cartera.Id,
            """SELECT "Id" FROM public."AsignacionesCartera" WHERE "Id" = @id FOR NO KEY UPDATE NOWAIT""");
        var puerta = new AutorizacionInboundConCobertura(datos.Administrador(datos.X), new TenantActualAmbiental { TenantId = datos.X.Id },
            new CoberturaObservada(new ResponsabilidadInbound(contexto), async () =>
            {
                await operacionRetenida.ComprobarBloqueoAsync();
                await carteraRetenida.ComprobarBloqueoAsync();
            }), reloj);
        var tipos = new TiposDuranteAlta(contexto, () =>
        {
            reloj.Ahora = inicio;
            return Task.CompletedTask;
        });
        var handler = new CrearRequisitoPropioCommandHandler(new PlantillaRequisitosRepository(contexto), tipos,
            new AlcanceDatosServiceFalso(), contexto, puerta, new TransaccionDeComando(contexto), new InvalidadorAlcanceInerte());
        var alta = new CrearRequisitoPropioCommand(plantilla.Id, "Permiso", AmbitoAplicacion.Trabajador, null, null,
            new(OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true, null,
                DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec), plantilla.Version);

        (await handler.Handle(alta, default)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        reloj.Ahora.Should().Be(inicio);
        await operacionRetenida.ComprobarLiberacionAsync();
        await carteraRetenida.ComprobarLiberacionAsync();
        await using var lectura = datos.Runtime(datos.X);
        (await lectura.TiposDocumento.AnyAsync(t => t.Nombre == alta.Nombre)).Should().BeFalse();
        (await lectura.PlantillasRequisitos.Include(p => p.Requisitos).SingleAsync()).Requisitos.Should().BeEmpty();
    }
}

// La conexión runtime ya está firmada. Cada intento usa una sentencia sin transacción explícita
// para poder repetir la misma lectura después del 55P03, sin el envoltorio de reintentos de EF.
internal sealed class SondaRetencionAlta(NpgsqlConnection conexion, Guid id, string sql)
{
    private bool _observado;

    private async Task<object?> LeerAsync()
    {
        await using var orden = new NpgsqlCommand(sql, conexion);
        orden.Parameters.AddWithValue("id", id);
        return await orden.ExecuteScalarAsync();
    }

    public async Task ComprobarBloqueoAsync()
    {
        var error = await FluentActions.Awaiting(() => LeerAsync()).Should().ThrowAsync<PostgresException>();
        error.Which.SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
        _observado = true;
    }

    public async Task ComprobarLiberacionAsync()
    {
        _observado.Should().BeTrue();
        (await LeerAsync()).Should().Be(id);
    }
}

internal sealed class TiposDuranteAlta(CaeManagerDbContext db, Func<Task> durante) : ITipoDocumentoRepository
{
    private readonly TipoDocumentoRepository _tipos = new(db);
    public Task<TipoDocumento?> ObtenerPorIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        _tipos.ObtenerPorIdAsync(id, cancellationToken);
    public Task<TipoDocumento?> ObtenerPorIdActualizadoAsync(Guid id, CancellationToken cancellationToken = default) =>
        _tipos.ObtenerPorIdActualizadoAsync(id, cancellationToken);
    public void Agregar(TipoDocumento tipoDocumento) => _tipos.Agregar(tipoDocumento);

    public async Task<bool> ExisteConNombreAsync(string nombre, Guid? excluirId = null, CancellationToken cancellationToken = default)
    {
        var existe = await _tipos.ExisteConNombreAsync(nombre, excluirId, cancellationToken);
        await durante();
        return existe;
    }
}
