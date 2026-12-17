using CaeManager.Application.Common;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.ActividadesContrato;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.EditarNoAplicaRequisito;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.MarcarNoAplicaRequisito;
using CaeManager.Application.Inbound.Requisitos.Commands.AjustesContrato;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.CatalogoBase;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.Requisitos;

/// <summary>
/// E05: los escritores que exigen el contrato de acceso abierto y escriben en otra entidad («No aplica», ajustes de requisito y
/// Actividades) leen el contrato con FOR SHARE (<see cref="ContratoAccesoRepository.ObtenerBloqueandoCierreAsync"/>). Con dos
/// conexiones de cae_app_runtime: un cierre sin confirmar hace esperar al escritor, que al confirmarse lo lee cerrado y no
/// escribe; y un escritor con el contrato bloqueado hace esperar al cierre.
/// </summary>
public partial class NoAplicaRequisitoCommandsBajoRuntimeTests
{
    private static readonly AtributosInclusionRequisito Inclusion = new(
        ModoVigenciaRequisito.LaPoneElDocumento, VigenciaMeses: null, ToleranciaDias: null, BloqueaAcceso: true,
        TiposContratacion.Todos, BloqueaPago: false, Criterio: null, AmbitoDocumentoRequisito.GeneralTec);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_cierre_impide_marcar_o_ampliar_un_No_aplica_que_esperaba_el_bloqueo(bool editar)
    {
        var alta = new MarcarNoAplicaRequisitoCommand(_contrato, _requisitoN2, _trabajador, "Solo acompaña",
            "Ana Ruiz", "Directora de PRL", _respaldo, Hoy.AddDays(5));
        if (editar)
        {
            await using var contexto = Contexto(_tceX.Id, _usuarioX);
            var marcado = await Marcar(contexto).Handle(alta, CancellationToken.None);
            marcado.EsExitoso.Should().BeTrue(marcado.Error.Mensaje);
            var original = await contexto.ExcepcionesRequisito.AsNoTracking().SingleAsync();
            var cambio = new EditarNoAplicaRequisitoCommand(original.Id, original.Version, alta.Motivo,
                alta.AutorizadoPorNombre, alta.AutorizadoPorCargo, _respaldo, Hoy.AddDays(30));
            await ExigirRechazoPorCierreAsync(async c => await Editar(c).Handle(cambio, CancellationToken.None), NoAplicaCerrado);
        }
        else
        {
            await ExigirRechazoPorCierreAsync(async c => await Marcar(c).Handle(alta, CancellationToken.None), NoAplicaCerrado);
        }

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var filas = await lectura.ExcepcionesRequisito.Where(e => e.ContratoAccesoId == _contrato).ToListAsync();
        if (editar)
            filas.Should().ContainSingle().Which.VigenteHasta.Should().Be(alta.VigenteHasta);
        else
            filas.Should().BeEmpty();
    }

    [Fact]
    public async Task El_cierre_impide_crear_un_ajuste_que_esperaba_el_bloqueo()
    {
        await ExigirRechazoPorCierreAsync(async c => await CrearAjusteAsync(c, Hoy));

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.AjustesRequisitoContrato.AnyAsync(a => a.ContratoAccesoId == _contrato)).Should().BeFalse();
    }

    /// <summary>
    /// El escritor reutiliza un contexto que ya sigue el contrato, leído abierto antes de que se confirmara el cierre. EF
    /// resolvería la relectura posterior al bloqueo a esa instancia con los valores viejos; el repositorio la suelta antes
    /// de releer, así que el comando ve el contrato cerrado y no escribe (Codex sobre 5213cca8f, hallazgo P2).
    /// </summary>
    [Fact]
    public async Task El_cierre_se_relee_bajo_el_bloqueo_aunque_el_escritor_ya_siguiera_el_contrato()
    {
        await ExigirRechazoPorCierreAsync(async c => await CrearAjusteAsync(c, Hoy), antesDeEscribir: async c =>
        {
            var seguido = await c.ContratosAcceso.SingleAsync(x => x.Id == _contrato);
            seguido.EstaAbierto.Should().BeTrue("el cierre aún no se ha confirmado cuando el escritor lee el contrato");
        });

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.AjustesRequisitoContrato.AnyAsync(a => a.ContratoAccesoId == _contrato)).Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task El_cierre_impide_sustituir_el_ajuste_en_vigor_o_editar_el_futuro(int diasHastaInicio)
    {
        var ajuste = await PrepararAjusteAsync(Hoy.AddDays(diasHastaInicio));
        var cambio = new CambiarAjusteRequisitoContratoCommand(ajuste.Id, null, Inclusion, "Otra exigencia",
            null, Hoy.AddDays(30), ajuste.Version);
        await ExigirRechazoPorCierreAsync(async c => await new CambiarAjusteRequisitoContratoCommandHandler(
            new AjusteRequisitoContratoRepository(c), new ContratoAccesoRepository(c), c, c, new TipoDocumentoRepository(c),
            new AlcanceDatosServiceFalso(), Usuario(), new TransaccionDeComando(c), c, Reloj, new AutorizacionQuePermite())
            .Handle(cambio, CancellationToken.None));

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        var unico = await lectura.AjustesRequisitoContrato.SingleAsync(a => a.ContratoAccesoId == _contrato);
        unico.Version.Should().Be(ajuste.Version);
        unico.VigenteHasta.Should().Be(ajuste.VigenteHasta);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_cierre_impide_alargar_el_ajuste_pero_permite_acortarlo(bool sinFin)
    {
        var ajuste = await PrepararAjusteAsync(Hoy);
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        // El disparador usa now() de esta transacción. En READ COMMITTED veremos el cierre una vez confirmado.
        await using var reduccion = await contexto.Database.BeginTransactionAsync();
        var diaCierre = await contexto.Database.SqlQueryRaw<DateOnly>(
            "SELECT (now() AT TIME ZONE 'Europe/Madrid')::date AS \"Value\"").SingleAsync();
        var relojCierre = new RelojFijo(DiaDeNegocio.InicioEnUtc(diaCierre));
        await ExigirRechazoPorCierreAsync(c => AcabarAsync(c, sinFin ? null : diaCierre.AddDays(30)), diaCierre: diaCierre);

        (await contexto.AjustesRequisitoContrato.AsNoTracking().SingleAsync()).VigenteHasta.Should().Be(ajuste.VigenteHasta);
        var reducido = await AcabarAsync(contexto, diaCierre);
        reducido.EsExitoso.Should().BeTrue(reducido.Error.Mensaje);
        await reduccion.CommitAsync();
        (await contexto.AjustesRequisitoContrato.AsNoTracking().SingleAsync()).VigenteHasta.Should().Be(diaCierre);

        Task<Result> AcabarAsync(CaeManagerDbContext c, DateOnly? fin) =>
            new AcabarAjusteRequisitoContratoCommandHandler(new AjusteRequisitoContratoRepository(c),
                new ContratoAccesoRepository(c), new AlcanceDatosServiceFalso(), new TransaccionDeComando(c),
                c, relojCierre, new AutorizacionQuePermite())
                .Handle(new AcabarAjusteRequisitoContratoCommand(ajuste.Id, fin, ajuste.Version), CancellationToken.None);
    }

    [Fact]
    public async Task El_cierre_impide_anadir_una_Actividad_pero_permite_quitar_la_anterior()
    {
        var pintura = new ActividadCatalogo("cierre-pintura", "Pintura");
        var soldadura = new ActividadCatalogo("cierre-soldadura", "Soldadura");
        await using (var siembra = Contexto(_tceX.Id))
        {
            siembra.CatalogoActividades.AddRange(pintura, soldadura);
            await siembra.SaveChangesAsync();
        }

        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var alta = await AnadirAsync(contexto, pintura.Id);
        alta.EsExitoso.Should().BeTrue(alta.Error.Mensaje);
        await ExigirRechazoPorCierreAsync(async c => await AnadirAsync(c, soldadura.Id));

        await using var retirada = Contexto(_tceX.Id, _usuarioX);
        var unica = await retirada.ActividadesContrato.AsNoTracking().SingleAsync(a => a.ContratoAccesoId == _contrato);
        unica.Id.Should().Be(alta.Valor);
        var resultado = await new QuitarActividadContratoCommandHandler(new ContratoAccesoRepository(retirada),
            new ActividadContratoRepository(retirada), new AlcanceDatosServiceFalso(), Usuario(), retirada,
            Reloj, new AutorizacionQuePermite(), new TenantActualAmbiental { TenantId = _tceX.Id },
            new InvalidadorAlcanceInerte(), retirada, new TransaccionDeComando(retirada))
            .Handle(new QuitarActividadContratoCommand(unica.Id, Hoy, "Fin de los trabajos", unica.Version), CancellationToken.None);
        resultado.EsExitoso.Should().BeTrue(resultado.Error.Mensaje);
        (await retirada.ActividadesContrato.AsNoTracking().SingleAsync()).VigenteHasta.Should().Be(Hoy);

        Task<Result<Guid>> AnadirAsync(CaeManagerDbContext c, Guid actividadId) =>
            new AnadirActividadContratoCommandHandler(new ContratoAccesoRepository(c), new ActividadContratoRepository(c),
                c, new AlcanceDatosServiceFalso(), Usuario(), new TransaccionDeComando(c), c, Reloj, new AutorizacionQuePermite(),
                new TenantActualAmbiental { TenantId = _tceX.Id }, new InvalidadorAlcanceInerte(), c)
                .Handle(new AnadirActividadContratoCommand(_contrato, actividadId), CancellationToken.None);
    }

    /// <summary>El otro orden: con el contrato bloqueado por un escritor, el cierre espera a que el escritor confirme.</summary>
    [Fact]
    public async Task El_cierre_espera_al_escritor_que_tiene_el_contrato_bloqueado()
    {
        await using var escritor = Contexto(_tceX.Id, _usuarioX);
        await using var transaccion = await escritor.Database.BeginTransactionAsync();
        var leido = await new ContratoAccesoRepository(escritor).ObtenerBloqueandoCierreAsync(_contrato);
        leido.Should().NotBeNull();
        leido!.EstaAbierto.Should().BeTrue();

        await using var cierre = Contexto(_tceX.Id, _usuarioX);
        await cierre.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)cierre.Database.GetDbConnection()).ProcessID;
        var cerrar = CerrarAsync(cierre);
        await EsperarAQueEspereAOtraTransaccionAsync((NpgsqlConnection)escritor.Database.GetDbConnection(), pid, cerrar);
        await transaccion.CommitAsync();
        await cerrar.WaitAsync(TimeSpan.FromSeconds(30));

        await using var lectura = Contexto(_tceX.Id, _usuarioX);
        (await lectura.ContratosAcceso.AsNoTracking().SingleAsync(c => c.Id == _contrato)).EstaAbierto.Should().BeFalse();

        async Task CerrarAsync(CaeManagerDbContext c)
        {
            var contrato = await c.ContratosAcceso.SingleAsync(x => x.Id == _contrato);
            contrato.Finalizar(Hoy, Hoy);
            await c.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Bloquear_el_contrato_sin_transaccion_lanza()
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);

        var bloquear = () => new ContratoAccesoRepository(contexto).ObtenerBloqueandoCierreAsync(_contrato);

        await bloquear.Should().ThrowAsync<InvalidOperationException>();
    }

    private const string NoAplicaCerrado = "NoAplicaRequisito.ContratoCerrado";
    private const string ContratoNoAjustable = "ContratoAcceso.TransicionNoPermitida";

    private CurrentUserServiceFalso Usuario() => new(_usuarioX, Roles.GestorCae, tenantOrigenId: _tceX.Id);

    private Task<Result<Guid>> CrearAjusteAsync(CaeManagerDbContext c, DateOnly inicio) =>
        new CrearAjusteRequisitoContratoCommandHandler(new AjusteRequisitoContratoRepository(c), new ContratoAccesoRepository(c),
            c, c, new TipoDocumentoRepository(c), new AlcanceDatosServiceFalso(), Usuario(), new TransaccionDeComando(c),
            c, Reloj, new AutorizacionQuePermite())
            .Handle(new CrearAjusteRequisitoContratoCommand(_contrato, null, null, _tipoDocumento, Inclusion,
                "Exigencia del contrato", inicio, Hoy.AddDays(5)), CancellationToken.None);

    private async Task<AjusteRequisitoContrato> PrepararAjusteAsync(DateOnly inicio)
    {
        await using var contexto = Contexto(_tceX.Id, _usuarioX);
        var alta = await CrearAjusteAsync(contexto, inicio);
        alta.EsExitoso.Should().BeTrue(alta.Error.Mensaje);
        return await contexto.AjustesRequisitoContrato.AsNoTracking().SingleAsync(a => a.Id == alta.Valor);
    }

    private async Task ExigirRechazoPorCierreAsync(Func<CaeManagerDbContext, Task<Result>> escribir, string codigo = ContratoNoAjustable,
        Func<CaeManagerDbContext, Task>? antesDeEscribir = null, DateOnly? diaCierre = null)
    {
        // El cierre, ya escrito y sin confirmar, retiene la fila del contrato. La escritura, en otra conexión de
        // cae_app_runtime, espera al pedir FOR SHARE; solo entonces se confirma el cierre.
        await using var cierre = Contexto(_tceX.Id, _usuarioX);
        await using var transaccion = await cierre.Database.BeginTransactionAsync();
        var contrato = await cierre.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
        contrato.Finalizar(diaCierre ?? Hoy, diaCierre ?? Hoy);
        await cierre.SaveChangesAsync();

        await using var escritor = Contexto(_tceX.Id, _usuarioX);
        await escritor.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)escritor.Database.GetDbConnection()).ProcessID;
        if (antesDeEscribir is not null)
            await antesDeEscribir(escritor);
        var pendiente = escribir(escritor);
        await EsperarAQueEspereAOtraTransaccionAsync((NpgsqlConnection)cierre.Database.GetDbConnection(), pid, pendiente);
        await transaccion.CommitAsync();

        // Tras la espera, la escritura lee el contrato ya cerrado y lo rechaza como regla de negocio, no como conflicto.
        var resultado = await pendiente.WaitAsync(TimeSpan.FromSeconds(30));
        resultado.Error.Codigo.Should().Be(codigo, "la escritura leyó el contrato después de que se confirmara el cierre");
    }
}
