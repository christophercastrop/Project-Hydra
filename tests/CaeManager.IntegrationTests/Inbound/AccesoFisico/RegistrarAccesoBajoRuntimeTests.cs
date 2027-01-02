using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.Comercial.Queries.LineaInboundVigente;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.CoordinacionPreventiva;
using CaeManager.Domain.Inbound.ControlAcceso;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.BandejaSalida;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Interceptors;
using CaeManager.IntegrationTests.Operaciones;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AccesoFisico;

/// <summary>
/// Registro de entrada y salida (AF-06b) bajo <c>cae_app_runtime</c> con contexto firmado. El Tenant TCE X tiene dos Centros con
/// contrato de acceso; la persona con el rol de Control de acceso tiene asignado solo el primero. Lo que se prueba aquí, y no en
/// Application: dos registros a la vez con la misma clave dejan una fila (el 23505 del índice único se trata como idempotente);
/// la fila que escribe el comando no la reescribe el runtime; y la portería no registra en un Centro que no tiene asignado, con
/// el repositorio de asignaciones real bajo RLS.
/// </summary>
public partial class RegistrarAccesoBajoRuntimeTests : IAsyncLifetime
{
    private readonly string _cadena = BaseDatosPostgresDePruebas.CadenaConexionUnica();
    private readonly Tenant _tceX = new("Tenant TCE X");
    private readonly Tenant _tecT = new("Tenant TEC T");
    private readonly Guid _gestor = Guid.NewGuid();
    private readonly Guid _portero = Guid.NewGuid();
    private readonly Guid _trabajador = Guid.NewGuid();
    private RegistroAcceso.LugarRegistroAcceso _asignado = null!;
    private RegistroAcceso.LugarRegistroAcceso _noAsignado = null!;
    private CredencialAcceso _credencial = null!;
    private Empresa? _cliente;
    private Empresa? _contratista;

    public async Task InitializeAsync()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            await contexto.Database.MigrateAsync();
            contexto.Tenants.AddRange(_tceX, _tecT);
            await contexto.SaveChangesAsync();
        }

        _asignado = await SembrarCentroAsync("Nave logística norte");
        _noAsignado = await SembrarCentroAsync("Nave logística sur");

        await using (var contexto = Contexto(_tceX.Id, _gestor, Roles.GestorCae))
        {
            _credencial = CredencialAcceso.Emitir(
                new CredencialAcceso.Sujeto(_tecT.Id, _trabajador, "Ana Pérez", "12345678Z"), _gestor, DateTime.UtcNow, serieAnterior: null);
            contexto.CredencialesAcceso.Add(_credencial);
            contexto.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(_portero, _asignado.CentroId));
            await contexto.SaveChangesAsync();
        }
    }

    public Task DisposeAsync() => BaseDatosPostgresDePruebas.EliminarAsync(_cadena);

    [Fact]
    public async Task Dos_registros_a_la_vez_con_la_misma_clave_dejan_una_fila_y_el_perdedor_lo_trata_como_idempotente()
    {
        var clave = Guid.NewGuid();
        await using var primero = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        await using var segundo = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var repositorios = new[] { new RegistroAccesoRepository(primero), new RegistroAccesoRepository(segundo) };
        foreach (var repositorio in repositorios)
            repositorio.Agregar(Entrada(_asignado, clave));

        var guardados = await Task.WhenAll(repositorios.Select(r => r.GuardarAsync(CancellationToken.None)));

        guardados.Should().BeEquivalentTo([true, false], "el índice único deja pasar uno; el otro recibe 23505 y no es un error");
        await using var control = Contexto(_tceX.Id);
        (await control.RegistrosAcceso.CountAsync(r => r.ClaveIdempotencia == clave)).Should().Be(1);

        // El perdedor es el que devolvió false, gane cual gane la carrera.
        var perdedor = Array.IndexOf(guardados, false);
        var contextoPerdedor = perdedor == 0 ? primero : segundo;
        contextoPerdedor.ChangeTracker.Entries().Should().NotContain(e => e.State == EntityState.Added,
            "la base rechazó el lote: si la fila perdedora siguiera Added, el siguiente guardado del circuito la reintentaría");
        (await repositorios[perdedor].ObtenerPorClaveAsync(clave, CancellationToken.None)).Should().NotBeNull(
            "tras descartar el lote fallido, el mismo contexto lee la fila ganadora");
        await contextoPerdedor.SaveChangesAsync();
        (await control.RegistrosAcceso.CountAsync(r => r.ClaveIdempotencia == clave)).Should().Be(1,
            "un guardado posterior del contexto perdedor no reintenta nada");
    }

    // Llama al handler directamente, sin el pipeline: que AutorizacionEscrituraBehavior deje pasar al rol ControlAcceso
    // (IComandoDeControlAcceso) lo fija AutorizacionEscrituraBehaviorTests.La_porteria_registra_una_salida. Lo que fija aquí es
    // el acotado del handler (el Centro asignado) y que el rol de runtime no reescribe la fila.
    [Fact]
    public async Task La_portería_registra_la_salida_en_su_Centro_y_el_runtime_no_reescribe_la_fila()
    {
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            contexto.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid()));
            await contexto.SaveChangesAsync();
        }

        var clave = Guid.NewGuid();
        Result<RegistroAccesoDto> resultado;
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            resultado = await Salida(contexto, _asignado.CentroId, clave);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
        resultado.Valor.Tipo.Should().Be(TipoRegistroAcceso.Salida);
        resultado.Valor.Veredicto.Should().Be(VeredictoRegistroAcceso.NoAutorizado,
            "sin evidencias el Trabajador no es apto hoy, y la salida se admite igual (D-4)");

        await using var runtime = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        foreach (var sentencia in new[]
                 {
                     $"UPDATE \"RegistrosAcceso\" SET \"VeredictoAlRegistrar\" = 'Autorizado' WHERE \"Id\" = '{resultado.Valor.RegistroId}'",
                     $"DELETE FROM \"RegistrosAcceso\" WHERE \"Id\" = '{resultado.Valor.RegistroId}'",
                 })
        {
            (await FluentActions.Awaiting(() => runtime.Database.ExecuteSqlRawAsync(sentencia)).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sentencia);
        }

        var fila = await runtime.RegistrosAcceso.AsNoTracking().SingleAsync(r => r.ClaveIdempotencia == clave);
        (fila.CentroId, fila.RegistradoPorUsuarioId).Should().Be((_asignado.CentroId, (Guid?)_portero));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Una_salida_empatada_en_hora_efectiva_cierra_la_entrada(int desfaseSegundos)
    {
        var ocurrido = DateTime.UtcNow.AddMinutes(-30);
        var sujeto = new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez");
        var entrada = RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            _asignado, sujeto, VeredictoRegistroAcceso.Autorizado, ocurrido, ocurrido, _portero, null, Guid.NewGuid());
        var registrado = ocurrido.AddSeconds(desfaseSegundos);
        var salida = RegistroAcceso.RegistrarSalida(entrada, MedioRegistroAcceso.PorteriaWeb, sujeto,
            VeredictoRegistroAcceso.Autorizado, desfaseSegundos < 0 ? registrado : ocurrido, registrado,
            _portero, null, Guid.NewGuid());

        var menor = Guid.CreateVersion7(new DateTimeOffset(ocurrido));
        var mayor = Guid.CreateVersion7(new DateTimeOffset(ocurrido.AddSeconds(1)));
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            // Si la corrección o el registro desempatan, el Id mayor es el de la entrada.
            var empataTambienElRegistro = desfaseSegundos == 0;
            contexto.Entry(entrada).Property(r => r.Id).CurrentValue = empataTambienElRegistro ? menor : mayor;
            contexto.Entry(salida).Property(r => r.Id).CurrentValue = empataTambienElRegistro ? mayor : menor;
            contexto.RegistrosAcceso.AddRange(entrada, salida);
            await contexto.SaveChangesAsync();
        }

        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            (await Salida(contexto, _asignado.CentroId, Guid.NewGuid())).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);

        await using var control = Contexto(_tceX.Id);
        (await control.RegistrosAcceso.Select(r => r.Id).ToListAsync()).Should().BeEquivalentTo([entrada.Id, salida.Id]);
    }

    [Fact]
    public async Task La_salida_con_QR_cierra_la_entrada_comprobada_y_no_una_posterior()
    {
        await SembrarEntradaAsync();
        await using var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var comprobada = await puesto.RegistrosAcceso.AsNoTracking().Select(r => r.Id).SingleAsync();

        // Otro puesto registra la salida y una entrada nueva.
        RegistroAcceso nueva;
        var clave = Guid.NewGuid();
        await using (var otro = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            (await Salida(otro, _asignado.CentroId, clave, entradaId: comprobada)).EsExitoso.Should().BeTrue();
            var ahora = DateTime.UtcNow;
            nueva = RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, _asignado,
                new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez"),
                VeredictoRegistroAcceso.Autorizado, ahora, ahora, _portero, null, Guid.NewGuid());
            otro.RegistrosAcceso.Add(nueva);
            await otro.SaveChangesAsync();
        }

        (await Salida(puesto, _asignado.CentroId, Guid.NewGuid(), entradaId: comprobada)).Error.Should().Be(RegistroAccesoErrores.EntradaDistinta);
        // La clave ya usada confirma su propia salida y no la de la entrada nueva.
        (await Salida(puesto, _asignado.CentroId, clave, entradaId: comprobada)).Valor.YaRegistrado.Should().BeTrue();
        (await Salida(puesto, _asignado.CentroId, clave, entradaId: nueva.Id)).Error.Should().Be(RegistroAccesoErrores.ClaveYaUsada);
        await using var control = Contexto(_tceX.Id);
        (await control.RegistrosAcceso.CountAsync()).Should().Be(3, "la entrada nueva sigue abierta");

        (await Salida(puesto, _asignado.CentroId, Guid.NewGuid(), entradaId: nueva.Id)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task La_salida_que_espera_a_otro_puesto_no_cierra_la_entrada_que_este_registra()
    {
        await SembrarEntradaAsync();
        await using var primero = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var comprobada = await primero.RegistrosAcceso.AsNoTracking().Select(r => r.Id).SingleAsync();
        await using var transaccion = await primero.Database.BeginTransactionAsync();
        (await Salida(primero, _asignado.CentroId, Guid.NewGuid(), entradaId: comprobada)).EsExitoso.Should().BeTrue();

        // La segunda salida ya espera al cerrojo cuando el primer puesto registra la entrada nueva y confirma las dos filas.
        await using var segundo = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var pendiente = Salida(segundo, _asignado.CentroId, Guid.NewGuid(), entradaId: comprobada);
        RegistroAcceso? nueva = null;
        var segunda = await ConfirmarTrasEsperaAsync(primero, pendiente, async () =>
        {
            var ahora = DateTime.UtcNow;
            nueva = RegistroAcceso.Registrar(TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, _asignado,
                new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez"),
                VeredictoRegistroAcceso.Autorizado, ahora, ahora, _portero, null, Guid.NewGuid());
            primero.RegistrosAcceso.Add(nueva);
            await primero.SaveChangesAsync();
        });

        segunda.Error.Should().Be(RegistroAccesoErrores.EntradaDistinta);
        await using var control = Contexto(_tceX.Id);
        var filas = await control.RegistrosAcceso.AsNoTracking().MasRecientesPrimero().ToListAsync();
        filas.Should().HaveCount(3);
        filas[0].Id.Should().Be(nueva!.Id, "la entrada nueva sigue abierta");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dos_salidas_del_mismo_ingreso_se_serializan_y_solo_la_primera_cierra_la_entrada(bool mismaClave)
    {
        await SembrarEntradaAsync();
        // Con claves distintas también cambia la cuenta. El candado de asignaciones no puede ocultar la falta
        // del cerrojo común a los dos puestos.
        var otroPortero = mismaClave ? _portero : Guid.NewGuid();
        if (!mismaClave)
        {
            await using var gestion = Contexto(_tceX.Id, _gestor, Roles.GestorCae);
            gestion.UsuariosControlAccesoCentro.Add(new UsuarioControlAccesoCentro(otroPortero, _asignado.CentroId));
            await gestion.SaveChangesAsync();
        }

        var clave = Guid.NewGuid();
        await using var primero = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        await using var transaccion = await primero.Database.BeginTransactionAsync();
        var primera = await Salida(primero, _asignado.CentroId, clave);
        primera.EsExitoso.Should().BeTrue();

        await using var segundo = Contexto(_tceX.Id, otroPortero, Roles.ControlAcceso);
        var pendiente = Salida(segundo, _asignado.CentroId, mismaClave ? clave : Guid.NewGuid(), portero: otroPortero);
        var segunda = await ConfirmarTrasEsperaAsync(primero, pendiente);

        if (mismaClave)
            (segunda.Valor.RegistroId, segunda.Valor.YaRegistrado).Should().Be((primera.Valor.RegistroId, true));
        else
            segunda.Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        await using var control = Contexto(_tceX.Id);
        (await control.RegistrosAcceso.CountAsync(r => r.Tipo == TipoRegistroAcceso.Salida)).Should().Be(1);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task La_salida_relee_la_asignacion_tras_esperar_al_Trabajador_o_a_la_retirada(bool esperaAlTrabajador, bool manual)
    {
        await SembrarEntradaAsync();
        await using var gestion = Contexto(_tceX.Id, _gestor, Roles.GestorCae);
        await using var transaccion = await gestion.Database.BeginTransactionAsync();
        var asignaciones = new UsuarioControlAccesoCentroRepository(gestion);
        // Si el puesto espera al Trabajador, la retirada aún debe poder tomar el candado de la cuenta.
        if (esperaAlTrabajador)
            await new RegistroAccesoRepository(gestion).BloquearDelTrabajadorEnCentroAsync(
                _tceX.Id, _asignado.CentroId, _tecT.Id, _trabajador);
        else
            await asignaciones.BloquearDeUsuarioAsync(_tceX.Id, _portero);

        await using var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var pendiente = manual
            ? SalidaManual(puesto, _asignado.CentroId, await puesto.RegistrosAcceso.Select(r => r.Id).SingleAsync())
            : Salida(puesto, _asignado.CentroId, Guid.NewGuid());
        var resultado = await ConfirmarTrasEsperaAsync(gestion, pendiente, async () =>
        {
            if (esperaAlTrabajador)
                await asignaciones.BloquearDeUsuarioAsync(_tceX.Id, _portero);
            asignaciones.Retirar((await asignaciones.ObtenerDeUsuarioAsync(_portero)).Single());
            await gestion.SaveChangesAsync();
        });

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        await using var control = Contexto(_tceX.Id);
        (await control.RegistrosAcceso.Select(r => r.Tipo).ToListAsync()).Should().Equal(TipoRegistroAcceso.Entrada);
    }

    [Fact]
    public async Task Salida_manual_solo_de_la_estancia_elegida_y_sin_autorizar_otra_entrada()
    {
        await SembrarEntradaAsync();
        await using var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var entrada = await puesto.RegistrosAcceso.SingleAsync();
        (await SalidaManual(puesto, _noAsignado.CentroId, entrada.Id)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await SalidaManual(puesto, _asignado.CentroId, Guid.NewGuid())).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        // El cambio a Gestor CAE deja sin efecto la antigua asignación de portería si el Centro queda fuera de su cartera.
        await using var gestion = Contexto(_tceX.Id, _portero, Roles.GestorCae);
        (await SalidaManual(gestion, _asignado.CentroId, entrada.Id, Roles.GestorCae))
            .Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);

        await using var otro = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var resultados = await Task.WhenAll(SalidaManual(puesto, _asignado.CentroId, entrada.Id),
            SalidaManual(otro, _asignado.CentroId, entrada.Id));
        resultados.Count(r => r.EsExitoso).Should().Be(1);
        resultados.Single(r => !r.EsExitoso).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);

        await using var control = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var salida = await control.RegistrosAcceso.SingleAsync(r => r.Tipo == TipoRegistroAcceso.Salida);
        salida.Medio.Should().Be(MedioRegistroAcceso.Manual);
        salida.RegistradoPorUsuarioId.Should().Be(_portero);
        salida.VeredictoAlRegistrar.Should().Be(VeredictoRegistroAcceso.NoAutorizado);
        salida.CredencialId.Should().Be(entrada.CredencialId);
        salida.ParticipacionContratoAccesoId.Should().Be(entrada.ParticipacionContratoAccesoId);
        var nueva = RegistroAcceso.RegistrarEnPorteria(salida, TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            _asignado, new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, DateTime.UtcNow, _portero, Guid.NewGuid(), null);
        control.RegistrosAcceso.Add(nueva);
        await control.SaveChangesAsync();
        (await SalidaManual(puesto, _asignado.CentroId, entrada.Id)).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        (await control.RegistrosAcceso.CountAsync()).Should().Be(3);
        (await SalidaManual(puesto, _asignado.CentroId, nueva.Id)).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Dos_personas_con_el_mismo_nombre_y_distinto_DNI_solo_sale_la_de_la_entrada_elegida()
    {
        var otra = CredencialAcceso.Emitir(
            new CredencialAcceso.Sujeto(_tecT.Id, Guid.NewGuid(), "Ana Pérez", "87654321X"), _gestor, DateTime.UtcNow, serieAnterior: null);
        otra.SujetoDocumentoIdentidad.Should().NotBe(_credencial.SujetoDocumentoIdentidad);
        await using (var gestion = Contexto(_tceX.Id, _gestor, Roles.GestorCae))
        {
            gestion.CredencialesAcceso.Add(otra);
            await gestion.SaveChangesAsync();
        }

        await using var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var primera = Entrada(_asignado, Guid.NewGuid());
        var segunda = RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, _asignado,
            new RegistroAcceso.Sujeto(otra.Id, _tecT.Id, otra.TrabajadorOrigenId, otra.SujetoNombre),
            VeredictoRegistroAcceso.Autorizado, primera.OcurridoEnUtc, primera.OcurridoEnUtc, _portero, null, Guid.NewGuid());
        puesto.RegistrosAcceso.AddRange(primera, segunda);
        await puesto.SaveChangesAsync();

        var lista = await ListaDePorteriaAsync(puesto);
        lista.Presentes.Select(p => p.Trabajador).Should().Equal("Ana Pérez", "Ana Pérez");
        var elegida = lista.Presentes.Single(p => p.EntradaParaSalidaManualId == segunda.Id);
        (await SalidaManual(puesto, _asignado.CentroId, elegida.EntradaParaSalidaManualId!.Value)).EsExitoso.Should().BeTrue();

        var salida = await puesto.RegistrosAcceso.SingleAsync(r => r.Tipo == TipoRegistroAcceso.Salida);
        salida.TrabajadorOrigenId.Should().Be(otra.TrabajadorOrigenId);
        salida.CredencialId.Should().Be(otra.Id);
        (await ListaDePorteriaAsync(puesto)).Presentes.Single().EntradaParaSalidaManualId.Should().Be(primera.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task La_lista_desactualizada_no_cierra_una_estancia_tras_la_salida_o_la_reentrada(bool vuelve)
    {
        await SembrarEntradaAsync();
        await using var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var mostrada = (await ListaDePorteriaAsync(puesto)).Presentes.Single().EntradaParaSalidaManualId!.Value;
        await using var otro = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        (await SalidaManual(otro, _asignado.CentroId, mostrada)).EsExitoso.Should().BeTrue();
        Guid? vigente = null;
        if (vuelve)
        {
            var salida = await otro.RegistrosAcceso.SingleAsync(r => r.Tipo == TipoRegistroAcceso.Salida);
            var nueva = RegistroAcceso.RegistrarEnPorteria(salida, TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
                _asignado, new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez"),
                VeredictoRegistroAcceso.Autorizado, DateTime.UtcNow, _portero, Guid.NewGuid(), null);
            otro.RegistrosAcceso.Add(nueva);
            await otro.SaveChangesAsync();
            vigente = nueva.Id;
        }

        (await SalidaManual(puesto, _asignado.CentroId, mostrada)).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        (await puesto.RegistrosAcceso.CountAsync(r => r.Tipo == TipoRegistroAcceso.Salida)).Should().Be(1);
        var actual = await ListaDePorteriaAsync(puesto);
        actual.Presentes.Should().HaveCount(vuelve ? 1 : 0);
        (actual.Presentes.SingleOrDefault()?.EntradaParaSalidaManualId).Should().Be(vigente);
    }

    private Task<PresentesAhoraDto> ListaDePorteriaAsync(CaeManagerDbContext puesto)
    {
        var usuario = new CurrentUserServiceFalso(_portero, Roles.ControlAcceso, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen);
        var consulta = new ObtenerPresentesAhoraEnPorteriaQueryHandler(puesto, puesto, puesto,
            new UsuarioControlAccesoCentroRepository(puesto), new AlcanceDatosServiceFalso(centroIds: []), usuario, new AutorizacionInbound(usuario));
        return consulta.Handle(new ObtenerPresentesAhoraEnPorteriaQuery(_asignado.CentroId), CancellationToken.None);
    }

    [Fact]
    public async Task La_rectificacion_conserva_el_original_sin_inventar_una_salida_y_no_cruza_Tenants()
    {
        await SembrarEntradaAsync();
        await using var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var original = await puesto.RegistrosAcceso.AsNoTracking().SingleAsync();
        var resultado = await SalidaManual(puesto, _asignado.CentroId, original.Id, rectificar: true);
        resultado.EsExitoso.Should().BeTrue();
        resultado.Valor.Tipo.Should().Be(TipoRegistroAcceso.Rectificacion);
        (await SalidaManual(puesto, _asignado.CentroId, original.Id, rectificar: true)).EsFallido.Should().BeTrue();
        await using var control = Contexto(_tceX.Id);
        var filas = await control.RegistrosAcceso.ToListAsync();
        filas.Should().HaveCount(2);
        filas.Single(r => r.Id == original.Id).OcurridoEnUtc.Should().Be(original.OcurridoEnUtc);
        var rectificacion = filas.Single(r => r.Tipo == TipoRegistroAcceso.Rectificacion);
        rectificacion.EntradaRectificadaId.Should().Be(original.Id);
        await ReversionInboundDePrueba.ExigirRechazoAsync(_cadena,
            new CaeManager.Migrations.PostgreSQL.Migrations.RectificaEntradaInbound(),
            "B037: la reversión perdería rectificaciones.");
        rectificacion.RegistradoPorUsuarioId.Should().Be(_portero);
        rectificacion.RegistradoEnUtc.Should().Be(rectificacion.OcurridoEnUtc);
        var traza = await control.RegistrosAuditoria.SingleAsync(r => r.Accion == RegistroAuditoria.AccionEntradaRectificada);
        traza.ActorRealUsuarioId.Should().Be(_portero);
        traza.EntidadId.Should().Be(rectificacion.Id);
        (await control.RegistrosAcceso.MovimientosEfectivos().AnyAsync()).Should().BeFalse();
        (await new RegistroAccesoRepository(control).UltimoDelTrabajadorEnCentroAsync(
            original.CentroId, original.TenantOrigenId, original.TrabajadorOrigenId)).Should().BeNull();
        await using var ajeno = Contexto(_tecT.Id);
        (await ajeno.RegistrosAcceso.AnyAsync(r => r.Id == original.Id || r.EntradaRectificadaId == original.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task Salida_manual_recupera_la_confirmacion_perdida_con_una_unica_traza_del_actor_real()
    {
        await SembrarEntradaAsync();
        var perdida = new PerdidaDeRespuestaDelCommit();
        await using var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso, perdida);
        var entradaId = await puesto.RegistrosAcceso.Select(r => r.Id).SingleAsync();
        var resultado = await SalidaManual(puesto, _asignado.CentroId, entradaId);

        perdida.Provocada.Should().BeTrue();
        resultado.EsExitoso.Should().BeTrue();
        await using var control = Contexto(_tceX.Id);
        var salida = await control.RegistrosAcceso.SingleAsync(r => r.Tipo == TipoRegistroAcceso.Salida);
        var traza = await control.RegistrosAuditoria.SingleAsync(r => r.Accion == RegistroAuditoria.AccionSalidaRegistrada);
        traza.ActorRealUsuarioId.Should().Be(_portero);
        traza.EntidadId.Should().Be(salida.Id);
    }

    [Fact]
    public async Task Rectificar_el_duplicado_historico_deja_la_entrada_anterior_abierta_hasta_la_salida_real()
    {
        await SembrarEntradaAsync();
        await using var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var original = await puesto.RegistrosAcceso.AsNoTracking().SingleAsync();
        var duplicada = RegistroAcceso.RegistrarEnPorteria(original, TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            _asignado, new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, DateTime.UtcNow, _portero, Guid.NewGuid(), null);
        puesto.RegistrosAcceso.Add(duplicada);
        await puesto.SaveChangesAsync();

        (await SalidaManual(puesto, _asignado.CentroId, original.Id, rectificar: true))
            .Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        (await SalidaManual(puesto, _asignado.CentroId, duplicada.Id, rectificar: true)).EsExitoso.Should().BeTrue();
        var registros = new RegistroAccesoRepository(puesto);
        var ultima = await registros.UltimoDelTrabajadorEnCentroAsync(_asignado.CentroId, _tecT.Id, _trabajador);
        (ultima?.Id).Should().Be(original.Id);
        (await SalidaManual(puesto, _asignado.CentroId, original.Id)).EsExitoso.Should().BeTrue();
        (await puesto.RegistrosAcceso.MovimientosEfectivos().MasRecientesPrimero().Select(r => r.Tipo).ToListAsync())
            .Should().Equal(TipoRegistroAcceso.Salida, TipoRegistroAcceso.Entrada);
        (await puesto.RegistrosAcceso.CountAsync()).Should().Be(4);
    }

    [Fact]
    public async Task La_rectificacion_que_espera_a_una_salida_real_no_anula_la_entrada_cerrada()
    {
        await SembrarEntradaAsync();
        await using var primero = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var entrada = await primero.RegistrosAcceso.AsNoTracking().SingleAsync();
        await using var transaccion = await primero.Database.BeginTransactionAsync();
        (await Salida(primero, _asignado.CentroId, Guid.NewGuid(), entradaId: entrada.Id)).EsExitoso.Should().BeTrue();
        await using var segundo = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var pendiente = SalidaManual(segundo, _asignado.CentroId, entrada.Id, rectificar: true);
        (await ConfirmarTrasEsperaAsync(primero, pendiente)).Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        (await segundo.RegistrosAcceso.MasRecientesPrimero().Select(r => r.Tipo).ToListAsync())
            .Should().Equal(TipoRegistroAcceso.Salida, TipoRegistroAcceso.Entrada);
    }

    private Task<Result<RegistroAccesoDto>> SalidaManual(CaeManagerDbContext contexto, Guid centroId, Guid entradaId,
        string rol = Roles.ControlAcceso, bool rectificar = false)
    {
        var usuario = new CurrentUserServiceFalso(_portero, rol, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen);
        var handler = new RegistrarSalidaManualCommandHandler(contexto, new UsuarioControlAccesoCentroRepository(contexto),
            new AlcanceDatosServiceFalso(centroIds: []), usuario, new AutorizacionInbound(usuario), new RegistroAccesoRepository(contexto),
            new TransaccionDeComando(contexto), new InvalidadorAlcanceInerte(), TimeProvider.System);
        return handler.Handle(new RegistrarSalidaManualCommand(centroId, entradaId) { RectificarEntradaErronea = rectificar }, CancellationToken.None);
    }

    private sealed class LineaParaConciliacion : IRequestHandler<LineaInboundVigenteQuery, bool>
    {
        public Task<bool> Handle(LineaInboundVigenteQuery request, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    [Fact]
    public async Task El_suceso_toma_las_empresas_presentes_al_ocurrir_aunque_la_salida_ya_se_haya_registrado()
    {
        await SembrarEntradaAsync();
        await using var contexto = Contexto(_tceX.Id, _gestor, Roles.GestorCae);
        var zona = new ZonaTrabajoCentro(_asignado.CentroId, "Muelle", _gestor, DateTime.UtcNow);
        contexto.Add(zona);
        await contexto.SaveChangesAsync();
        await using (var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            (await Salida(puesto, _asignado.CentroId, Guid.NewGuid())).EsExitoso.Should().BeTrue();

        var entrada = await contexto.RegistrosAcceso.SingleAsync(r => r.Tipo == TipoRegistroAcceso.Entrada);
        var salida = await contexto.RegistrosAcceso.SingleAsync(r => r.Tipo == TipoRegistroAcceso.Salida);
        var usuario = new CurrentUserServiceFalso(_gestor, Roles.GestorCae, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen);
        using var servicios = new ServiceCollection()
            .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaParaConciliacion()).BuildServiceProvider();
        var comando = new GestionarSucesoCentroCommandHandler(new AutorizacionInbound(usuario),
            new MatricesConcurrenciaCentro(contexto), new PlanificacionCentro(contexto),
            new SucesosPreventivosCentro(contexto, new BandejaSalidaEventos(contexto, TimeProvider.System)),
            contexto, new AlcanceDatosServiceFalso(), new InvalidadorAlcanceInerte(), new TenantActualAmbiental { TenantId = _tceX.Id },
            usuario, new Mediator(servicios), new TransaccionDeComando(contexto), TimeProvider.System);

        async Task<Guid[]> Empresas(DateTime instante)
        {
            var registrar = new RegistrarSuceso(zona.Id, TipoSucesoPreventivo.Incidente, instante, "Material en el paso");
            var resultado = await comando.Handle(new(_asignado.CentroId, registrar), default);
            resultado.EsExitoso.Should().BeTrue();
            var id = resultado.Valor;
            return (await contexto.Set<SucesoPreventivoCentro>().AsNoTracking().SingleAsync(s => s.Id == id)).EmpresasPresentesCentro;
        }

        (await Empresas(entrada.OcurridoEnUtc.AddMicroseconds(-1))).Should().BeEmpty();
        (await Empresas(entrada.OcurridoEnUtc)).Should().Equal(_asignado.EmpresaContratistaId);
        (await Empresas(salida.OcurridoEnUtc.AddMicroseconds(-1))).Should().Equal(_asignado.EmpresaContratistaId);
        (await Empresas(salida.OcurridoEnUtc)).Should().BeEmpty();
        (await contexto.RegistrosAcceso.CountAsync()).Should().Be(2);

        await using var segundo = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        var erronea = RegistroAcceso.RegistrarEnPorteria(salida, TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb,
            _asignado, new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, DateTime.UtcNow, _portero, Guid.NewGuid(), null);
        segundo.RegistrosAcceso.Add(erronea);
        await segundo.SaveChangesAsync();
        (await SalidaManual(segundo, _asignado.CentroId, erronea.Id, rectificar: true)).EsExitoso.Should().BeTrue();
        // El suceso se declara después de rectificar, pero ocurrió antes. El disparador comprueba el mismo corte.
        var instanteErroneo = await contexto.RegistrosAcceso.Where(r => r.Id == erronea.Id).Select(r => r.OcurridoEnUtc).SingleAsync();
        (await Empresas(instanteErroneo)).Should().BeEmpty();
    }

    [Fact]
    public async Task Conciliacion_relee_la_credencial_y_la_salida_sin_modificar_la_bitacora()
    {
        await SembrarEntradaAsync();
        await using var contexto = Contexto(_tceX.Id, _gestor);
        var usuario = new CurrentUserServiceFalso(_gestor, Roles.GestorCae, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen);
        using var servicios = new ServiceCollection()
            .AddSingleton<IRequestHandler<LineaInboundVigenteQuery, bool>>(new LineaParaConciliacion()).BuildServiceProvider();
        var handler = new ObtenerConciliacionAccesoQueryHandler(contexto, contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), new AutorizacionInbound(usuario), new Mediator(servicios),
            new InvalidadorAlcanceInerte(), new TenantActualAmbiental { TenantId = _tceX.Id }, usuario);
        var consulta = new ObtenerConciliacionAccesoQuery(_asignado.CentroId);
        // Cada consulta conserva su instante de corte, y la segunda ya debe incluir la salida.
        var reloj = new RelojDePrueba.RelojActualizable();
        var concurrencia = new ObtenerConcurrenciaCentroQueryHandler(contexto, contexto, new AlcanceDatosServiceFalso(),
            new AutorizacionInbound(usuario), new Mediator(servicios), new InvalidadorAlcanceInerte(),
            new TenantActualAmbiental { TenantId = _tceX.Id }, usuario, reloj,
            new CaeManager.Infrastructure.Inbound.Persistence.MatricesConcurrenciaCentro(contexto));
        var simular = new ObtenerConcurrenciaCentroQuery(_asignado.CentroId, []);
        (await concurrencia.Handle(simular, default))!.Presencias.Single().Presentes.Should().Be(1);
        var primera = (await handler.Handle(consulta, default))!;
        primera.Presentes.Should().Be(1);
        var fila = primera.Incidencias.Should().ContainSingle().Subject;
        fila.CredencialDeEntradaEmitida.Should().BeTrue();
        fila.VinculoActual.Should().Be(EstadoVinculoEntrada.ParticipacionNoAcreditada);
        fila.AlEntrar.Should().Be(VeredictoRegistroAcceso.Autorizado);
        await using (var cambio = Contexto(_tceX.Id))
        {
            var credencial = await cambio.CredencialesAcceso.SingleAsync(c => c.Id == _credencial.Id);
            credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _gestor, DateTime.UtcNow);
            await cambio.SaveChangesAsync();
        }
        (await handler.Handle(consulta, default))!.Incidencias.Single().CredencialDeEntradaEmitida.Should().BeFalse();
        await using (var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            (await Salida(puesto, _asignado.CentroId, Guid.NewGuid())).EsExitoso.Should().BeTrue();
        (await handler.Handle(consulta, default))!.Presentes.Should().Be(0);
        reloj.Actualizar();
        (await concurrencia.Handle(simular, default))!.Presencias.Should().BeEmpty();
        (await contexto.RegistrosAcceso.CountAsync()).Should().Be(2);
    }

    private async Task SembrarEntradaAsync()
    {
        await using var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
        contexto.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid()));
        await contexto.SaveChangesAsync();
    }

    private async Task<Result<RegistroAccesoDto>> ConfirmarTrasEsperaAsync(
        CaeManagerDbContext primero, Task<Result<RegistroAccesoDto>> pendiente, Func<Task>? antesDeConfirmar = null)
    {
        var pid = ((NpgsqlConnection)primero.Database.GetDbConnection()).ProcessID;
        Result<RegistroAccesoDto> resultado;
        try
        {
            await EsperaDeBloqueoEnPostgres.BloqueadaPorAsync(_cadena, pid, pendiente,
                "la salida debe esperar a que se confirme la operación concurrente");
            if (antesDeConfirmar is not null)
                await antesDeConfirmar();
        }
        finally
        {
            await primero.Database.CommitTransactionAsync();
            resultado = await pendiente;
        }
        return resultado;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task El_cerrojo_exige_una_transaccion_con_lecturas_actualizadas(bool conInstantaneaPrevia)
    {
        await using var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);

        await using var transaccion = conInstantaneaPrevia
            ? await contexto.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead)
            : null;

        await FluentActions.Awaiting(() => new RegistroAccesoRepository(contexto).BloquearDelTrabajadorEnCentroAsync(
                _tceX.Id, _asignado.CentroId, _tecT.Id, _trabajador, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task La_portería_no_registra_en_un_Centro_que_no_tiene_asignado()
    {
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            contexto.RegistrosAcceso.Add(Entrada(_noAsignado, Guid.NewGuid()));
            await contexto.SaveChangesAsync();
        }

        Result<RegistroAccesoDto> resultado;
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            resultado = await Salida(contexto, _noAsignado.CentroId, Guid.NewGuid());

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        await using var control = Contexto(_tceX.Id);
        (await control.RegistrosAcceso.CountAsync(r => r.Tipo == TipoRegistroAcceso.Salida)).Should().Be(0);
    }

    // DI-4 (opción A): con el token caducado, la salida se registra bajo el runtime sobre la entrada abierta de esa credencial,
    // y sin ella responde «credencial no válida» sin fila.
    [Fact]
    public async Task La_portería_registra_la_salida_con_el_token_caducado_solo_sobre_la_entrada_abierta_de_esa_credencial()
    {
        Result<RegistroAccesoDto> sinEntrada;
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            sinEntrada = await Salida(contexto, _asignado.CentroId, Guid.NewGuid(), diasFechaMaxima: -1);
        sinEntrada.Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);

        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            contexto.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid()));
            await contexto.SaveChangesAsync();
        }

        var clave = Guid.NewGuid();
        Result<RegistroAccesoDto> resultado;
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            resultado = await Salida(contexto, _asignado.CentroId, clave, diasFechaMaxima: -1);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
        (resultado.Valor.Tipo, resultado.Valor.Veredicto).Should().Be((TipoRegistroAcceso.Salida, VeredictoRegistroAcceso.NoAutorizado));
        await using var control = Contexto(_tceX.Id);
        var fila = await control.RegistrosAcceso.AsNoTracking().SingleAsync(r => r.ClaveIdempotencia == clave);
        (fila.CentroId, fila.CredencialId, fila.RegistradoPorUsuarioId).Should().Be((_asignado.CentroId, _credencial.Id, (Guid?)_portero));
        (await control.RegistrosAcceso.CountAsync(r => r.Tipo == TipoRegistroAcceso.Salida)).Should().Be(1);
    }

    // Decisión del 2026-11-25: quien tiene una entrada abierta siempre puede salir. Con la credencial revocada (leída de la base
    // bajo RLS, sin seguimiento), la salida se registra bajo el runtime sobre la entrada abierta de esa credencial, como No
    // autorizado; sin ella, «credencial no válida» sin fila.
    [Fact]
    public async Task La_portería_registra_la_salida_con_la_credencial_revocada_solo_sobre_la_entrada_abierta_de_esa_credencial()
    {
        await using (var contexto = Contexto(_tceX.Id))
        {
            var credencial = await contexto.CredencialesAcceso.SingleAsync(c => c.Id == _credencial.Id);
            credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _gestor, DateTime.UtcNow);
            await contexto.SaveChangesAsync();
        }

        Result<RegistroAccesoDto> sinEntrada;
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            sinEntrada = await Salida(contexto, _asignado.CentroId, Guid.NewGuid());
        sinEntrada.Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);

        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
        {
            contexto.RegistrosAcceso.Add(Entrada(_asignado, Guid.NewGuid()));
            await contexto.SaveChangesAsync();
        }

        var clave = Guid.NewGuid();
        Result<RegistroAccesoDto> resultado;
        await using (var contexto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            resultado = await Salida(contexto, _asignado.CentroId, clave);

        resultado.EsExitoso.Should().BeTrue(resultado.Error.Codigo);
        (resultado.Valor.Tipo, resultado.Valor.Veredicto).Should().Be((TipoRegistroAcceso.Salida, VeredictoRegistroAcceso.NoAutorizado));
        await using var control = Contexto(_tceX.Id);
        var fila = await control.RegistrosAcceso.AsNoTracking().SingleAsync(r => r.ClaveIdempotencia == clave);
        (fila.CentroId, fila.CredencialId).Should().Be((_asignado.CentroId, _credencial.Id));
        (await control.CredencialesAcceso.AsNoTracking().SingleAsync(c => c.Id == _credencial.Id)).Estado
            .Should().Be(EstadoCredencialAcceso.Revocada, "registrar la salida no toca la credencial");
    }

    [Fact]
    public async Task Tras_la_emergencia_el_carne_anterior_no_cierra_la_entrada_y_el_regenerado_si()
    {
        var carpeta = Directory.CreateTempSubdirectory("porteria-");
        try
        {
            var proteccion = new EphemeralDataProtectionProvider();
            FirmanteCredencialAcceso Abrir() => new(
                new LlaveroCredencialAcceso(Path.Combine(carpeta.FullName, "llavero.json"), proteccion),
                Options.Create(new OpcionesFirmaCredencialAcceso()));
            var emisor = Abrir();
            var porteria = Abrir();
            var centro = _asignado.CentroId;
            string Firmar(CredencialAcceso carnet) => emisor.Firmar(new CredencialParaFirmar(carnet.Id, carnet.Serie,
                [new CentroConFechaMaxima(centro, DiaDeNegocio.Hoy().AddDays(30))])).Single();
            var anterior = Firmar(_credencial);
            var inicial = emisor.ClavesPublicasVigentes().Single().Kid;
            (porteria.Verificar(anterior)?.Kid).Should().Be(inicial);
            var entrada = Entrada(_asignado, Guid.NewGuid());
            await using (var puesto = Contexto(_tceX.Id, _portero, Roles.ControlAcceso))
            {
                puesto.RegistrosAcceso.Add(entrada);
                await puesto.SaveChangesAsync();
            }

            emisor.Rotar();
            var trasOrdinaria = Firmar(_credencial);
            var activa = emisor.ClavesPublicasVigentes().Single(c => c.Activa).Kid;
            activa.Should().NotBe(inicial);
            (porteria.Verificar(anterior)?.Kid).Should().Be(inicial);
            (porteria.Verificar(trasOrdinaria)?.Kid).Should().Be(activa);

            emisor.RotarDeEmergencia(emisor.NuevoKid(), new(activa));
            (await IntentarSalidaAsync(anterior)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
            (await IntentarSalidaAsync(trasOrdinaria)).Error.Should().Be(RegistroAccesoErrores.CredencialNoValida);
            string renovado;
            await using (var gestion = Contexto(_tceX.Id, _gestor, Roles.GestorCae))
            {
                (await gestion.RegistrosAcceso.AnyAsync(r => r.Tipo == TipoRegistroAcceso.Salida)).Should().BeFalse();
                var carnet = await gestion.CredencialesAcceso.SingleAsync(c => c.Id == _credencial.Id);
                carnet.Regenerar(carnet.SujetoNombre, carnet.SujetoDocumentoIdentidad, _gestor, DateTime.UtcNow);
                await gestion.SaveChangesAsync();
                renovado = Firmar(carnet);
            }

            var salida = await IntentarSalidaAsync(renovado);
            salida.EsExitoso.Should().BeTrue(salida.Error.Codigo);
            await using var control = Contexto(_tceX.Id);
            var regenerada = await control.CredencialesAcceso.SingleAsync(c => c.Id == _credencial.Id);
            regenerada.Serie.Should().Be(_credencial.Serie + 1);
            regenerada.RegeneradaPorUsuarioId.Should().Be(_gestor);
            (porteria.Verificar(renovado)?.Serie).Should().Be(regenerada.Serie);
            var fila = await control.RegistrosAcceso.SingleAsync(r => r.Tipo == TipoRegistroAcceso.Salida);
            (fila.CredencialId, fila.CentroId, fila.RegistradoPorUsuarioId).Should().Be((_credencial.Id, centro, (Guid?)_portero));

            async Task<Result<RegistroAccesoDto>> IntentarSalidaAsync(string token)
            {
                await using var db = Contexto(_tceX.Id, _portero, Roles.ControlAcceso);
                var usuario = new CurrentUserServiceFalso(_portero, Roles.ControlAcceso, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen);
                var handler = new RegistrarSalidaCommandHandler(porteria, new CredencialAccesoRepository(db),
                    new UsuarioControlAccesoCentroRepository(db), db, db, db, db, new AlcanceDatosServiceFalso(),
                    usuario, new AutorizacionInbound(usuario), new RegistroAccesoRepository(db), new TransaccionDeComando(db), TimeProvider.System);
                return await handler.Handle(new RegistrarSalidaCommand(token, centro, Guid.NewGuid(), entrada.Id), CancellationToken.None);
            }
        }
        finally
        {
            carpeta.Delete(recursive: true);
        }
    }

    private async Task<Result<RegistroAccesoDto>> Salida(
        CaeManagerDbContext contexto, Guid centroId, Guid clave, int diasFechaMaxima = 30, Guid? portero = null, Guid? entradaId = null)
    {
        // Sin decir otra, la última entrada, abierta o ya cerrada: repetir una salida dice la misma.
        entradaId ??= await contexto.RegistrosAcceso.AsNoTracking()
            .Where(r => r.CentroId == centroId && r.Tipo == TipoRegistroAcceso.Entrada)
            .MasRecientesPrimero().Select(r => (Guid?)r.Id).FirstOrDefaultAsync() ?? Guid.NewGuid();
        var usuario = new CurrentUserServiceFalso(portero ?? _portero, Roles.ControlAcceso, tenantOrigenId: _tceX.Id, papel: PapelActivo.TenantDeOrigen);
        var handler = new RegistrarSalidaCommandHandler(
            new FirmanteQueAcepta(_credencial, centroId, diasFechaMaxima), new CredencialAccesoRepository(contexto),
            new UsuarioControlAccesoCentroRepository(contexto), contexto, contexto, contexto, contexto,
            new AlcanceDatosServiceFalso(), usuario, new AutorizacionInbound(usuario),
            new RegistroAccesoRepository(contexto), new TransaccionDeComando(contexto), TimeProvider.System);
        return await handler.Handle(new RegistrarSalidaCommand("token", centroId, clave, entradaId.Value), CancellationToken.None);
    }

    private RegistroAcceso Entrada(RegistroAcceso.LugarRegistroAcceso lugar, Guid clave)
    {
        var ahora = DateTime.UtcNow.AddMinutes(-30);
        return RegistroAcceso.Registrar(
            TipoRegistroAcceso.Entrada, MedioRegistroAcceso.PorteriaWeb, lugar,
            new RegistroAcceso.Sujeto(_credencial.Id, _tecT.Id, _trabajador, "Ana Pérez"),
            VeredictoRegistroAcceso.Autorizado, ahora, ahora, _portero, null, clave);
    }

    private async Task<RegistroAcceso.LugarRegistroAcceso> SembrarCentroAsync(string nombre)
    {
        await using var contexto = Contexto(_tceX.Id);
        if (_cliente is null)
        {
            _cliente = Empresa.CrearComoCliente("Cliente empresarial de X", "B10380186", false, null, null);
            _contratista = new Empresa("Montajes Moncayo S.L.", "B10380194");
            contexto.Empresas.AddRange(_cliente, _contratista);
        }

        var cliente = _cliente;
        var contratista = _contratista!;
        var centro = new Centro(cliente.Id, cliente.Id, nombre);
        contexto.Centros.Add(centro);
        await contexto.SaveChangesAsync();
        var contrato = ContratoAcceso.Crear(cliente.Id, centro.Id, contratista.Id, DiaDeNegocio.Hoy().AddDays(-10), null, null);
        contexto.ContratosAcceso.Add(contrato);
        await contexto.SaveChangesAsync();
        return new RegistroAcceso.LugarRegistroAcceso(centro.Id, contrato.Id, contratista.Id);
    }

    // Sin usuario: identidad propietaria (siembra y lectura de control). Con usuario: cae_app_runtime con contexto firmado.
    private CaeManagerDbContext Contexto(Guid tenantId, Guid? usuario = null, string rol = Roles.GestorCae,
        PerdidaDeRespuestaDelCommit? perdida = null, bool sistema = false)
    {
        ICurrentUserService? usuarioActual = usuario is { } id ? new CurrentUserServiceFalso(id, rol, tenantOrigenId: tenantId)
            : sistema ? new CurrentUserServiceFalso() : null;
        var tenant = new TenantActualAmbiental { TenantId = tenantId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(
            usuarioActual is null ? _cadena : BaseDatosPostgresDePruebas.CadenaComoRuntime(_cadena),
            n => n.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"));
        if (usuario is { } actor)
            opciones.AddInterceptors(new AuditoriaInterceptor(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(actor))));
        if (perdida is not null)
            opciones.AddInterceptors(perdida);
        opciones.AddInterceptors(new TenantSelladoInterceptor(tenant));
        if (usuarioActual is not null)
            opciones.AddInterceptors(new TenantRlsConnectionInterceptor(tenant, new SinTenantSeleccionado(),
                usuarioActual, BaseDatosPostgresDePruebas.FirmanteContextoRls),
                new ConcurrenciaOptimistaInterceptor());
        return new(opciones.Options, new EphemeralDataProtectionProvider(), tenant);
    }

    /// <summary>
    /// La firma se prueba en AF-05a; aquí cualquier token es la credencial sembrada en el Centro pedido, con la fecha máxima a
    /// <paramref name="diasFechaMaxima"/> días de hoy (negativa: caducado).
    /// </summary>
    private sealed class FirmanteQueAcepta(CredencialAcceso credencial, Guid centroId, int diasFechaMaxima = 30) : IFirmanteCredencialAcceso
    {
        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencialParaFirmar) => throw new NotSupportedException();

        public CredencialVerificada Verificar(string? token) =>
            new("k1", credencial.Id, credencial.Serie, [new CentroConFechaMaxima(centroId, DiaDeNegocio.Hoy().AddDays(diasFechaMaxima))]);

        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => [];
    }

    private sealed class SinTenantSeleccionado : IClienteActivoSeleccionado
    {
        public Guid? TenantIdSeleccionado => null;
        public Guid? AsignacionOperacionIdSeleccionada => null;
        public Guid? SesionPrivilegiadaIdSeleccionada => null;
    }
}
