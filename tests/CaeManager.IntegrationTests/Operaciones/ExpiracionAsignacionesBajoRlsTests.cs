using CaeManager.Domain.Empresas;
using CaeManager.Domain.Operaciones;
using CaeManager.Domain.Tenants;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Coordinacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Operaciones;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Operaciones;

/// <summary>
/// <b>El job de expiración de asignaciones, tal como corre en producción:</b>
/// conectado como <c>cae_app_runtime</c>, con el interceptor de sesión real y sin
/// usuario. Es la condición que el test anterior
/// (<see cref="CorreccionesRevisionF1Tests"/>) no reproducía: aquel conecta como
/// propietario de la base y sin interceptor, así que la política
/// <c>posicion_en_la_asignacion</c> no le ata y el job "funcionaba".
///
/// <para>
/// Bajo el rol restringido, sin <c>AmbitoTenantExplicito</c>, el interceptor fija
/// <c>app.tenant_id</c> y <c>app.tenant_origen_id</c> a cadena vacía y el job ve
/// cero filas: las Asignaciones vencidas siguen Vigentes (y ocupan los índices
/// únicos parciales, 23505 al dar de alta la sustituta) y las Programadas no se
/// activan nunca.
/// </para>
///
/// <para>
/// Nota sobre la migración <c>20260820230549_RlsCatalogosDeAsignacion</c>: su
/// comentario afirma que el job de expiración "opera como propietario". Era falso
/// desde que el tráfico de la aplicación pasó a <c>cae_app_runtime</c>; la
/// migración ya está aplicada y no se reescribe, así que la corrección queda
/// aquí y en el propio job.
/// </para>
///
/// Todos los casos usan una Asignación de Operación <b>externa</b>: el Tenant
/// operador (un Operador CAE externo) no es el Tenant propietario. Es el caso en
/// que <c>app.tenant_id</c> y <c>app.tenant_origen_id</c> divergen, y el que
/// demuestra que recorrer por Tenant propietario basta.
/// </summary>
public class ExpiracionAsignacionesBajoRlsTests
{
    [Fact]
    public async Task Bajo_el_rol_de_runtime_cierra_las_vencidas_y_activa_las_programadas_de_cada_Tenant_propietario()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);

        var propietarioA = new Tenant("Propietario A expiración", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioC = new Tenant("Propietario C expiración", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioSuspendido = new Tenant("Propietario suspendido expiración", PerfilVocabularioTenant.ClienteDirecto);
        propietarioSuspendido.Suspender();
        var operadorExterno = new Tenant("Operador CAE externo expiración", PerfilVocabularioTenant.Consultora);

        // Asignación de Operación Vigente con la vigencia ya pasada: propietario A,
        // operada por el Operador CAE externo.
        var operacionVencida = AsignacionOperacion.Externa(
            propietarioA.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);

        // Asignación de Cartera Programada cuya vigencia ya empezó, sobre una
        // operación vigente del propietario C operada por el mismo Operador CAE externo.
        var operacionDeC = AsignacionOperacion.Externa(
            propietarioC.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var carteraProgramada = AsignacionCartera.Externa(
            operacionDeC, usuarioId: Guid.NewGuid(), rol: Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: ahora.AddHours(-1), vigenciaHasta: null, ahora: hace3h);

        // La vigencia de una asignación no deja de correr porque su Tenant
        // propietario esté suspendido: el job anterior (como propietario de la
        // base) no distinguía estados, y este tampoco.
        var operacionVencidaDeSuspendido = AsignacionOperacion.Externa(
            propietarioSuspendido.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);

        operacionVencida.Estado.Should().Be(EstadoAsignacion.Vigente, "precondición de la siembra");
        carteraProgramada.Estado.Should().Be(EstadoAsignacion.Programada, "precondición de la siembra");

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(propietarioA, propietarioC, propietarioSuspendido, operadorExterno);
            propietarioBd.AsignacionesOperacion.AddRange(operacionVencida, operacionDeC, operacionVencidaDeSuspendido);
            propietarioBd.AsignacionesCartera.Add(carteraProgramada);
            await propietarioBd.SaveChangesAsync();
        }

        var job = new ExpiracionAsignacionesHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            new LiderSiempre(),
            NullLogger<ExpiracionAsignacionesHostedService>.Instance);

        await job.ProcesarAsync(CancellationToken.None);

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario);

        var vencida = await verificacion.AsignacionesOperacion.AsNoTracking().SingleAsync(o => o.Id == operacionVencida.Id);
        vencida.Estado.Should().Be(EstadoAsignacion.Cerrada,
            "la vigencia terminó hace una hora; bajo cae_app_runtime el job tiene que verla y cerrarla");
        vencida.MotivoCierre.Should().Be(MotivoCierreAsignacion.Expirada);

        var programada = await verificacion.AsignacionesCartera.AsNoTracking().SingleAsync(c => c.Id == carteraProgramada.Id);
        programada.Estado.Should().Be(EstadoAsignacion.Vigente,
            "su vigencia empezó hace una hora y su operación está vigente");

        var deSuspendido = await verificacion.AsignacionesOperacion.AsNoTracking()
            .SingleAsync(o => o.Id == operacionVencidaDeSuspendido.Id);
        deSuspendido.Estado.Should().Be(EstadoAsignacion.Cerrada,
            "la suspensión del Tenant propietario no congela la vigencia de sus asignaciones");

        var operacionVigente = await verificacion.AsignacionesOperacion.AsNoTracking().SingleAsync(o => o.Id == operacionDeC.Id);
        operacionVigente.Estado.Should().Be(EstadoAsignacion.Vigente, "sin fecha de fin, no se toca");
    }

    /// <summary>
    /// La fecha de fin de un apoyo (D-5) la cierra este job. Cerrar la cartera no basta: la fila
    /// heredada de Operador Delegado autoriza el Tenant por sí sola
    /// (<c>TenantsBeneficiariosAutorizados.EstaAutorizadoAsync</c>), así que una cartera externa
    /// que caduca tiene que llevársela, igual que la retirada. Bajo <c>cae_app_runtime</c> y con
    /// el recorrido de producción (ámbito = Tenant propietario, sin usuario).
    /// </summary>
    [Fact]
    public async Task Al_caducar_una_cartera_externa_se_borra_la_fila_heredada_de_quien_ya_no_tiene_otra_cartera_vigente()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var propietario = new Tenant("Propietario con apoyo que caduca", PerfilVocabularioTenant.ClienteDirecto);
        var operadorExterno = new Tenant("Operador CAE externo del apoyo que caduca", PerfilVocabularioTenant.Consultora);
        var operacion = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var vinculo = new DelegacionTenant(operadorExterno.Id, propietario.Id);

        var apoyoQueCaduca = Guid.NewGuid();
        var gestorSinFecha = Guid.NewGuid();
        var carteraQueCaduca = AsignacionCartera.Externa(
            operacion, apoyoQueCaduca, Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);
        var carteraSinFecha = AsignacionCartera.Externa(
            operacion, gestorSinFecha, Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(propietario, operadorExterno);
            propietarioBd.DelegacionesTenant.Add(vinculo);
            OperacionExternaAmparada.Agregar(propietarioBd, operacion, vinculo);
            propietarioBd.AsignacionesCartera.AddRange(carteraQueCaduca, carteraSinFecha);
            propietarioBd.AsignacionesOperadorDelegadoConRevocadas.AddRange(
                new AsignacionOperadorDelegado(vinculo.Id, apoyoQueCaduca, Roles.GestorCae),
                new AsignacionOperadorDelegado(vinculo.Id, gestorSinFecha, Roles.GestorCae));
            await propietarioBd.SaveChangesAsync();
        }

        var job = new ExpiracionAsignacionesHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            new LiderSiempre(),
            NullLogger<ExpiracionAsignacionesHostedService>.Instance);

        await job.ProcesarAsync(CancellationToken.None);

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario);
        var caducada = await verificacion.AsignacionesCartera.AsNoTracking().SingleAsync(c => c.Id == carteraQueCaduca.Id);
        caducada.Estado.Should().Be(EstadoAsignacion.Cerrada);
        caducada.MotivoCierre.Should().Be(MotivoCierreAsignacion.Expirada);

        var filas = await verificacion.AsignacionesOperadorDelegadoConRevocadas.IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.DelegacionTenantId == vinculo.Id).Select(f => f.UsuarioId).ToListAsync();
        filas.Should().Equal([gestorSinFecha],
            "la fila heredada de quien caducó autoriza el Tenant por sí sola y se va con la cartera; la de quien sigue vigente no se toca");
        (await verificacion.AsignacionesCartera.AsNoTracking().SingleAsync(c => c.Id == carteraSinFecha.Id))
            .Estado.Should().Be(EstadoAsignacion.Vigente, "sin fecha de fin, no caduca");
    }

    /// <summary>
    /// Las dos mitades de «solo si no le queda otra cartera vigente de Outbound del mismo Operador
    /// CAE»: a quien le queda otra cartera Outbound vigente del mismo Operador CAE en ese Tenant
    /// propietario se le conserva la fila heredada; a quien esa otra se le cierra en el mismo pase
    /// (cae con su operación), no. Desde B-02a una cartera de otro servicio ni la sostiene ni la
    /// mueve: a quien solo le queda una Inbound se le quita, y la Inbound que caduca no se lleva la
    /// fila de Outbound de quien no tiene más cartera. Y una cartera de otro Operador CAE sobre el
    /// mismo Tenant propietario tampoco la sostiene: ese estado es inválido (el usuario pertenece
    /// al Tenant del Operador CAE de su cartera) y ante él se falla cerrado.
    ///
    /// <para>
    /// La «otra» Outbound cuelga de una segunda operación externa del mismo Operador CAE, acotada
    /// por un Cliente empresarial: IX_AsignacionesOperacion_DelegacionTotalVigente admite una sola
    /// operación externa del Tenant entero por propietario y servicio, y la cartera es siempre el
    /// Tenant entero (D-7), así que lo acotado vive en la operación. Hasta la tercera revisión de
    /// Codex la «otra» colgaba de la operación raíz del Tenant propietario, cuyo Operador CAE es
    /// el interno (el propio Tenant propietario) y no el externo del usuario: un estado inválido
    /// que la prueba exigía conservar.
    /// </para>
    /// </summary>
    [Fact]
    public async Task Al_caducar_una_cartera_externa_la_fila_heredada_solo_la_sostiene_otra_cartera_Outbound_vigente_del_mismo_Operador_CAE()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var haceUnaHora = ahora.AddHours(-1);
        var operadorExterno = new Tenant("Operador CAE externo de las dos carteras", PerfilVocabularioTenant.Consultora);
        var otroOperadorExterno = new Tenant("Otro Operador CAE externo del mismo propietario", PerfilVocabularioTenant.Consultora);
        var propietarioConOtra = new Tenant("Propietario donde queda otra cartera", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioSinOtra = new Tenant("Propietario donde caen las dos", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioSoloInbound = new Tenant("Propietario donde solo queda la Inbound", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioInboundCaduca = new Tenant("Propietario donde caduca la Inbound", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioOtroOperador = new Tenant("Propietario donde queda una cartera de otro Operador CAE", PerfilVocabularioTenant.ClienteDirecto);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(
                operadorExterno, otroOperadorExterno, propietarioConOtra, propietarioSinOtra, propietarioSoloInbound,
                propietarioInboundCaduca, propietarioOtroOperador);
            await propietarioBd.SaveChangesAsync();
        }

        // El Cliente empresarial que acota la segunda operación: la FK del ámbito exige una Empresa del Tenant propietario.
        var clienteConOtra = await SembrarClienteAsync(arnes.CadenaPropietario, propietarioConOtra.Id, "B12345674");
        var clienteSinOtra = await SembrarClienteAsync(arnes.CadenaPropietario, propietarioSinOtra.Id, "B10380186");
        var clienteOtroOperador = await SembrarClienteAsync(arnes.CadenaPropietario, propietarioOtroOperador.Id, "B10380194");

        AsignacionOperacion Operacion(Tenant propietario, ServicioCae servicio) =>
            AsignacionOperacion.Externa(
                propietario.Id, operadorExterno.Id, servicio, AmbitoAsignacion.Universal,
                vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        AsignacionOperacion Acotada(Tenant propietario, Tenant operador, Guid clienteId) =>
            AsignacionOperacion.Externa(
                propietario.Id, operador.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteId),
                vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        AsignacionCartera Cartera(AsignacionOperacion operacion, Guid usuario, DateTime? hasta) =>
            AsignacionCartera.Externa(
                operacion, usuario, Roles.GestorCae, AmbitoAsignacion.Universal,
                vigenciaDesde: hace3h, vigenciaHasta: hasta, ahora: hace3h);

        var conOtra = Guid.NewGuid();
        var outboundConOtra = Operacion(propietarioConOtra, ServicioCae.Outbound);
        var acotadaConOtra = Acotada(propietarioConOtra, operadorExterno, clienteConOtra);
        var vinculoConOtra = new DelegacionTenant(operadorExterno.Id, propietarioConOtra.Id);
        var caducaConOtra = Cartera(outboundConOtra, conOtra, haceUnaHora);
        var laQueQueda = Cartera(acotadaConOtra, conOtra, null);

        var sinOtra = Guid.NewGuid();
        var outboundSinOtra = Operacion(propietarioSinOtra, ServicioCae.Outbound);
        var acotadaQueExpira = Acotada(propietarioSinOtra, operadorExterno, clienteSinOtra);
        var vinculoSinOtra = new DelegacionTenant(operadorExterno.Id, propietarioSinOtra.Id);
        var caducaSinOtra = Cartera(outboundSinOtra, sinOtra, haceUnaHora);
        var laQueCaeConSuOperacion = Cartera(acotadaQueExpira, sinOtra, null);

        // Estado inválido a propósito: la cartera que queda es de otro Operador CAE para un usuario del primero.
        var conOtraDeOtroOperador = Guid.NewGuid();
        var outboundOtroOperador = Operacion(propietarioOtroOperador, ServicioCae.Outbound);
        var deOtroOperador = Acotada(propietarioOtroOperador, otroOperadorExterno, clienteOtroOperador);
        var vinculoOtroOperador = new DelegacionTenant(operadorExterno.Id, propietarioOtroOperador.Id);
        var caducaOtroOperador = Cartera(outboundOtroOperador, conOtraDeOtroOperador, haceUnaHora);
        var laDeOtroOperador = Cartera(deOtroOperador, conOtraDeOtroOperador, null);

        var soloInbound = Guid.NewGuid();
        var outboundSoloInbound = Operacion(propietarioSoloInbound, ServicioCae.Outbound);
        var inboundSoloInbound = Operacion(propietarioSoloInbound, ServicioCae.Inbound);
        var vinculoSoloInbound = new DelegacionTenant(operadorExterno.Id, propietarioSoloInbound.Id);
        var caducaSoloInbound = Cartera(outboundSoloInbound, soloInbound, haceUnaHora);
        var laInboundQueQueda = Cartera(inboundSoloInbound, soloInbound, null);

        var sinCarteraOutbound = Guid.NewGuid();
        var inboundQueCaduca = Operacion(propietarioInboundCaduca, ServicioCae.Inbound);
        var vinculoInboundCaduca = new DelegacionTenant(operadorExterno.Id, propietarioInboundCaduca.Id);
        var caducaLaInbound = Cartera(inboundQueCaduca, sinCarteraOutbound, haceUnaHora);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            // Las Outbound del par con su delegación de Operador CAE externo nacen amparadas por ella; la Inbound y
            // la del otro Operador CAE (sin delegación de su par) se siembran sin origen.
            OperacionExternaAmparada.Agregar(propietarioBd, outboundConOtra, vinculoConOtra);
            OperacionExternaAmparada.Agregar(propietarioBd, acotadaConOtra, vinculoConOtra);
            OperacionExternaAmparada.Agregar(propietarioBd, outboundSinOtra, vinculoSinOtra);
            OperacionExternaAmparada.Agregar(propietarioBd, acotadaQueExpira, vinculoSinOtra);
            OperacionExternaAmparada.Agregar(propietarioBd, outboundSoloInbound, vinculoSoloInbound);
            OperacionExternaAmparada.Agregar(propietarioBd, outboundOtroOperador, vinculoOtroOperador);
            propietarioBd.AsignacionesOperacion.AddRange(inboundSoloInbound, inboundQueCaduca, deOtroOperador);
            // Vence en este pase para que su cartera caiga con ella; se emite sin fecha de fin para que la cartera nazca bajo una vigente.
            propietarioBd.Entry(acotadaQueExpira).Property(o => o.VigenciaHasta).CurrentValue = haceUnaHora;
            propietarioBd.DelegacionesTenant.AddRange(
                vinculoConOtra, vinculoSinOtra, vinculoSoloInbound, vinculoInboundCaduca, vinculoOtroOperador);
            propietarioBd.AsignacionesCartera.AddRange(
                caducaConOtra, laQueQueda, caducaSinOtra, laQueCaeConSuOperacion, caducaSoloInbound, laInboundQueQueda, caducaLaInbound,
                caducaOtroOperador, laDeOtroOperador);
            propietarioBd.AsignacionesOperadorDelegadoConRevocadas.AddRange(
                new AsignacionOperadorDelegado(vinculoConOtra.Id, conOtra, Roles.GestorCae),
                new AsignacionOperadorDelegado(vinculoSinOtra.Id, sinOtra, Roles.GestorCae),
                new AsignacionOperadorDelegado(vinculoSoloInbound.Id, soloInbound, Roles.GestorCae),
                new AsignacionOperadorDelegado(vinculoInboundCaduca.Id, sinCarteraOutbound, Roles.CoordinadorCae),
                new AsignacionOperadorDelegado(vinculoOtroOperador.Id, conOtraDeOtroOperador, Roles.GestorCae));
            await propietarioBd.SaveChangesAsync();
        }

        var job = new ExpiracionAsignacionesHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            new LiderSiempre(),
            NullLogger<ExpiracionAsignacionesHostedService>.Instance);

        await job.ProcesarAsync(CancellationToken.None);

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario);
        var estados = await verificacion.AsignacionesCartera.AsNoTracking()
            .ToDictionaryAsync(c => c.Id, c => c.Estado);
        estados[caducaConOtra.Id].Should().Be(EstadoAsignacion.Cerrada, "control: la que tenía fecha caducó");
        estados[laQueQueda.Id].Should().Be(EstadoAsignacion.Vigente);
        estados[caducaSinOtra.Id].Should().Be(EstadoAsignacion.Cerrada, "control: la que tenía fecha caducó");
        estados[laQueCaeConSuOperacion.Id].Should().Be(EstadoAsignacion.Cerrada, "control: su operación expiró en este pase");
        estados[caducaSoloInbound.Id].Should().Be(EstadoAsignacion.Cerrada, "control: la que tenía fecha caducó");
        estados[laInboundQueQueda.Id].Should().Be(EstadoAsignacion.Vigente);
        estados[caducaLaInbound.Id].Should().Be(EstadoAsignacion.Cerrada, "control: la Inbound con fecha también caduca");
        estados[caducaOtroOperador.Id].Should().Be(EstadoAsignacion.Cerrada, "control: la que tenía fecha caducó");
        estados[laDeOtroOperador.Id].Should().Be(EstadoAsignacion.Vigente);

        var filas = await verificacion.AsignacionesOperadorDelegadoConRevocadas.IgnoreQueryFilters().AsNoTracking()
            .Select(f => f.UsuarioId).ToListAsync();
        filas.Should().Contain(conOtra,
            "le queda otra cartera Outbound vigente del mismo Operador CAE en ese Tenant propietario, que sigue necesitando la fila");
        filas.Should().NotContain(conOtraDeOtroOperador,
            "la cartera que le queda es de otro Operador CAE: estado inválido, no sostiene la fila de esta delegación y se falla cerrado");
        filas.Should().NotContain(sinOtra,
            "su otra cartera se cierra en el mismo pase: aunque todavía figure vigente en la base, no sostiene la fila");
        filas.Should().NotContain(soloInbound,
            "la fila heredada abre Outbound, y una cartera Inbound vigente no la mantiene viva (B-02a)");
        filas.Should().Contain(sinCarteraOutbound,
            "la cartera Inbound que caduca no concedió el acceso de Outbound y no se lo lleva (B-02a)");
    }

    /// <summary>
    /// Cuarta revisión de Codex (B-02a), las dos mitades que faltaban de la regla compartida:
    /// <list type="bullet">
    /// <item>La otra cartera Outbound del mismo Operador CAE externo solo sostiene la fila heredada si su
    /// Asignación de Operación Outbound está vigente: bajo una operación suspendida, la cartera sigue figurando
    /// vigente pero no da acceso por la vía de Operación, y la fila se retira (falla cerrada; una suspendida no
    /// guarda la fila para cuando se reanude).</item>
    /// <item>La cartera que cae <b>solo</b> porque expira su operación (cascada del job) se lleva también la
    /// fila heredada, salvo que quede otra cartera que la sostenga. Antes la conservaba, y la fila seguía
    /// autorizando el Tenant mientras la delegación siguiera activa. Una Inbound que cae en cascada no mueve
    /// la fila de Outbound.</item>
    /// </list>
    /// Bajo <c>cae_app_runtime</c> y con el recorrido de producción (ámbito = Tenant propietario, sin usuario).
    /// </summary>
    [Fact]
    public async Task La_fila_heredada_solo_la_sostiene_otra_cartera_cuya_operacion_Outbound_siga_vigente_y_la_cascada_la_retira()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var haceUnaHora = ahora.AddHours(-1);
        var operadorExterno = new Tenant("Operador CAE externo de la cascada", PerfilVocabularioTenant.Consultora);
        var propietarioSuspendida = new Tenant("Propietario donde la otra operación está suspendida", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioCascada = new Tenant("Propietario cuya operación expira", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioCascadaConOtra = new Tenant("Propietario cuya operación expira y queda otra", PerfilVocabularioTenant.ClienteDirecto);
        var propietarioCascadaInbound = new Tenant("Propietario cuya operación Inbound expira", PerfilVocabularioTenant.ClienteDirecto);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(
                operadorExterno, propietarioSuspendida, propietarioCascada, propietarioCascadaConOtra, propietarioCascadaInbound);
            await propietarioBd.SaveChangesAsync();
        }

        var clienteSuspendida = await SembrarClienteAsync(arnes.CadenaPropietario, propietarioSuspendida.Id, "B10380202");
        var clienteCascadaConOtra = await SembrarClienteAsync(arnes.CadenaPropietario, propietarioCascadaConOtra.Id, "B10380210");

        AsignacionOperacion Operacion(Tenant propietario, ServicioCae servicio) =>
            AsignacionOperacion.Externa(
                propietario.Id, operadorExterno.Id, servicio, AmbitoAsignacion.Universal,
                vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        AsignacionOperacion Acotada(Tenant propietario, Guid clienteId) =>
            AsignacionOperacion.Externa(
                propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(clienteId),
                vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        AsignacionCartera Cartera(AsignacionOperacion operacion, Guid usuario, DateTime? hasta) =>
            AsignacionCartera.Externa(
                operacion, usuario, Roles.GestorCae, AmbitoAsignacion.Universal,
                vigenciaDesde: hace3h, vigenciaHasta: hasta, ahora: hace3h);

        // La otra cartera cuelga de una operación suspendida.
        var conOtraSuspendida = Guid.NewGuid();
        var outboundSuspendida = Operacion(propietarioSuspendida, ServicioCae.Outbound);
        var suspendida = Acotada(propietarioSuspendida, clienteSuspendida);
        var vinculoSuspendida = new DelegacionTenant(operadorExterno.Id, propietarioSuspendida.Id);
        var caducaConSuspendida = Cartera(outboundSuspendida, conOtraSuspendida, haceUnaHora);
        var bajoLaSuspendida = Cartera(suspendida, conOtraSuspendida, null);
        suspendida.Suspender();

        // Cascada: la única cartera, sin fecha propia, cae porque expira su operación.
        var soloCascada = Guid.NewGuid();
        var outboundQueExpira = Operacion(propietarioCascada, ServicioCae.Outbound);
        var vinculoCascada = new DelegacionTenant(operadorExterno.Id, propietarioCascada.Id);
        var caeConSuOperacion = Cartera(outboundQueExpira, soloCascada, null);

        // Cascada con otra cartera vigente bajo una operación vigente: la fila se conserva.
        var cascadaConOtra = Guid.NewGuid();
        var outboundQueExpiraConOtra = Operacion(propietarioCascadaConOtra, ServicioCae.Outbound);
        var acotadaVigente = Acotada(propietarioCascadaConOtra, clienteCascadaConOtra);
        var vinculoCascadaConOtra = new DelegacionTenant(operadorExterno.Id, propietarioCascadaConOtra.Id);
        var caeConSuOperacionConOtra = Cartera(outboundQueExpiraConOtra, cascadaConOtra, null);
        var laQueQueda = Cartera(acotadaVigente, cascadaConOtra, null);

        // Cascada Inbound: la cartera Inbound que cae con su operación no se lleva la fila de Outbound.
        var cascadaInbound = Guid.NewGuid();
        var inboundQueExpira = Operacion(propietarioCascadaInbound, ServicioCae.Inbound);
        var vinculoCascadaInbound = new DelegacionTenant(operadorExterno.Id, propietarioCascadaInbound.Id);
        var inboundCaeConSuOperacion = Cartera(inboundQueExpira, cascadaInbound, null);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            // Las Outbound nacen amparadas por la delegación de Operador CAE externo de su par; la Inbound, sin origen.
            OperacionExternaAmparada.Agregar(propietarioBd, outboundSuspendida, vinculoSuspendida);
            OperacionExternaAmparada.Agregar(propietarioBd, suspendida, vinculoSuspendida);
            OperacionExternaAmparada.Agregar(propietarioBd, outboundQueExpira, vinculoCascada);
            OperacionExternaAmparada.Agregar(propietarioBd, outboundQueExpiraConOtra, vinculoCascadaConOtra);
            OperacionExternaAmparada.Agregar(propietarioBd, acotadaVigente, vinculoCascadaConOtra);
            propietarioBd.AsignacionesOperacion.Add(inboundQueExpira);
            // Vencen en este pase para que sus carteras caigan con ellas; se emiten sin fecha de fin para que las
            // carteras nazcan bajo operaciones vigentes.
            foreach (var queExpira in new[] { outboundQueExpira, outboundQueExpiraConOtra, inboundQueExpira })
                propietarioBd.Entry(queExpira).Property(o => o.VigenciaHasta).CurrentValue = haceUnaHora;
            propietarioBd.DelegacionesTenant.AddRange(
                vinculoSuspendida, vinculoCascada, vinculoCascadaConOtra, vinculoCascadaInbound);
            propietarioBd.AsignacionesCartera.AddRange(
                caducaConSuspendida, bajoLaSuspendida, caeConSuOperacion, caeConSuOperacionConOtra, laQueQueda,
                inboundCaeConSuOperacion);
            propietarioBd.AsignacionesOperadorDelegadoConRevocadas.AddRange(
                new AsignacionOperadorDelegado(vinculoSuspendida.Id, conOtraSuspendida, Roles.GestorCae),
                new AsignacionOperadorDelegado(vinculoCascada.Id, soloCascada, Roles.GestorCae),
                new AsignacionOperadorDelegado(vinculoCascadaConOtra.Id, cascadaConOtra, Roles.GestorCae),
                new AsignacionOperadorDelegado(vinculoCascadaInbound.Id, cascadaInbound, Roles.GestorCae));
            await propietarioBd.SaveChangesAsync();
        }

        var job = new ExpiracionAsignacionesHostedService(
            arnes.Servicios.GetRequiredService<IServiceScopeFactory>(),
            new LiderSiempre(),
            NullLogger<ExpiracionAsignacionesHostedService>.Instance);

        await job.ProcesarAsync(CancellationToken.None);

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario);
        var estados = await verificacion.AsignacionesCartera.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Estado);
        estados[caducaConSuspendida.Id].Should().Be(EstadoAsignacion.Cerrada, "control: la que tenía fecha caducó");
        estados[bajoLaSuspendida.Id].Should().Be(EstadoAsignacion.Vigente,
            "precondición: la otra cartera sigue figurando vigente; es su operación la que está suspendida");
        estados[caeConSuOperacion.Id].Should().Be(EstadoAsignacion.Cerrada, "control: su operación expiró en este pase");
        estados[caeConSuOperacionConOtra.Id].Should().Be(EstadoAsignacion.Cerrada, "control: su operación expiró en este pase");
        estados[laQueQueda.Id].Should().Be(EstadoAsignacion.Vigente);
        estados[inboundCaeConSuOperacion.Id].Should().Be(EstadoAsignacion.Cerrada, "control: la Inbound también cae con su operación");

        var filas = await verificacion.AsignacionesOperadorDelegadoConRevocadas.IgnoreQueryFilters().AsNoTracking()
            .Select(f => f.UsuarioId).ToListAsync();
        filas.Should().NotContain(conOtraSuspendida,
            "la otra cartera cuelga de una operación suspendida: no da acceso por la vía de Operación ni sostiene la fila");
        filas.Should().NotContain(soloCascada,
            "la cartera cayó porque expiró su operación y no le queda otra: la fila heredada se va con ella");
        filas.Should().Contain(cascadaConOtra,
            "le queda otra cartera Outbound vigente del mismo Operador CAE bajo una operación vigente");
        filas.Should().Contain(cascadaInbound,
            "la cartera Inbound que cae con su operación no concedió el acceso de Outbound y no se lo lleva (B-02a)");
    }

    /// <summary>
    /// Revisión puente de la ronda 5 de B-02a: el pase toma el candado exclusivo de cartera de cada titular cuya
    /// fila heredada decide, con la misma clave que <c>BloqueoCarteraUsuario</c>, y lo retiene hasta el COMMIT. Se
    /// llama al pase con una transacción de fuera abierta (el pase se une a ella) y, antes de confirmar, otra
    /// conexión intenta el mismo candado: no lo consigue para el titular y sí para alguien que no lo es. Sin el
    /// candado, una revocación de la otra cartera del mismo Gestor CAE leería esa cartera como vigente a la vez
    /// que el pase y los dos conservarían la fila.
    /// </summary>
    [Fact]
    public async Task El_pase_retiene_el_candado_de_cartera_del_titular_cuya_fila_heredada_decide_hasta_confirmar()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var operadorExterno = new Tenant("Operador CAE externo del candado", PerfilVocabularioTenant.Consultora);
        var propietario = new Tenant("Propietario del candado", PerfilVocabularioTenant.ClienteDirecto);
        var titular = Guid.NewGuid();
        var ajeno = Guid.NewGuid();

        var operacion = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var vinculo = new DelegacionTenant(operadorExterno.Id, propietario.Id);
        var caduca = AsignacionCartera.Externa(
            operacion, titular, Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(operadorExterno, propietario);
            propietarioBd.DelegacionesTenant.Add(vinculo);
            OperacionExternaAmparada.Agregar(propietarioBd, operacion, vinculo);
            propietarioBd.AsignacionesCartera.Add(caduca);
            propietarioBd.AsignacionesOperadorDelegadoConRevocadas.Add(
                new AsignacionOperadorDelegado(vinculo.Id, titular, Roles.GestorCae));
            await propietarioBd.SaveChangesAsync();
        }

        await using var pase = CrearContextoPropietario(arnes.CadenaPropietario);
        await using var transaccion = await pase.Database.BeginTransactionAsync();
        await ExpiracionAsignacionesHostedService.ProcesarParaPruebasAsync(
            pase, NullLogger<ExpiracionAsignacionesHostedService>.Instance, CancellationToken.None);

        (await OtraConexionConsigueElCandadoAsync(arnes.CadenaPropietario, titular)).Should().BeFalse(
            "el pase decidió la fila heredada del titular y retiene su candado exclusivo de cartera hasta confirmar");
        (await OtraConexionConsigueElCandadoAsync(arnes.CadenaPropietario, ajeno)).Should().BeTrue(
            "control: el candado de alguien sin cartera en el pase está libre");

        await transaccion.CommitAsync();
        (await OtraConexionConsigueElCandadoAsync(arnes.CadenaPropietario, titular)).Should().BeTrue(
            "tras el COMMIT el candado se libera");

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario);
        (await verificacion.AsignacionesOperadorDelegadoConRevocadas.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(f => f.UsuarioId == titular))
            .Should().BeFalse("control: la única cartera caducó y la fila se retiró en la misma transacción");
    }

    /// <summary>
    /// Sexta revisión de Codex de B-02a (ALTA): un conflicto de versión en una asignación Inbound que alguien cambia
    /// a la vez que el job no deshace ni impide el cierre de la cartera Outbound que caduca ni el borrado de su fila
    /// heredada, que autoriza el Tenant por sí sola. El conflicto se provoca de verdad: justo antes del guardado que
    /// cierra la operación Inbound vencida, otra conexión renueva su versión, y el UPDATE del job afecta a cero
    /// filas. Con los dos servicios en un solo guardado, ese fallo arrastraba al Outbound y la fila seguía viva hasta
    /// otro ciclo. El pase de Outbound va primero y confirma solo; el job informa del fallo del otro pase.
    /// </summary>
    [Fact]
    public async Task Un_conflicto_en_una_asignacion_Inbound_no_impide_cerrar_la_Outbound_ni_retirar_su_fila_heredada()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var operadorExterno = new Tenant("Operador CAE externo del conflicto Inbound", PerfilVocabularioTenant.Consultora);
        var propietario = new Tenant("Propietario con Outbound e Inbound en conflicto", PerfilVocabularioTenant.ClienteDirecto);
        var titular = Guid.NewGuid();

        var outbound = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var inboundVencida = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);
        var vinculo = new DelegacionTenant(operadorExterno.Id, propietario.Id);
        var carteraQueCaduca = AsignacionCartera.Externa(
            outbound, titular, Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(operadorExterno, propietario);
            propietarioBd.DelegacionesTenant.Add(vinculo);
            OperacionExternaAmparada.Agregar(propietarioBd, outbound, vinculo);
            propietarioBd.AsignacionesOperacion.Add(inboundVencida);
            propietarioBd.AsignacionesCartera.Add(carteraQueCaduca);
            propietarioBd.AsignacionesOperadorDelegadoConRevocadas.Add(
                new AsignacionOperadorDelegado(vinculo.Id, titular, Roles.GestorCae));
            await propietarioBd.SaveChangesAsync();
        }

        var conflicto = new ConflictoDeVersionEnServicio(arnes.CadenaPropietario, ServicioCae.Inbound);
        await using var pase = CrearContextoPropietario(arnes.CadenaPropietario, conflicto);

        var ciclo = () => ExpiracionAsignacionesHostedService.ProcesarParaPruebasAsync(
            pase, NullLogger<ExpiracionAsignacionesHostedService>.Instance, CancellationToken.None);

        (await ciclo.Should().ThrowAsync<AggregateException>("el job informa del pase que falló"))
            .Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<DbUpdateConcurrencyException>();
        conflicto.Provocado.Should().BeTrue("precondición: el guardado del pase Inbound chocó con el cambio concurrente");

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario);
        var cartera = await verificacion.AsignacionesCartera.AsNoTracking().SingleAsync(c => c.Id == carteraQueCaduca.Id);
        cartera.Estado.Should().Be(EstadoAsignacion.Cerrada, "el conflicto Inbound no deshace el cierre de la cartera Outbound");
        cartera.MotivoCierre.Should().Be(MotivoCierreAsignacion.Expirada);
        (await verificacion.AsignacionesOperadorDelegadoConRevocadas.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(f => f.UsuarioId == titular))
            .Should().BeFalse("la fila heredada de su única cartera Outbound se retira en el pase de Outbound, que confirma solo");
        (await verificacion.AsignacionesOperacion.AsNoTracking().SingleAsync(o => o.Id == inboundVencida.Id))
            .Estado.Should().Be(EstadoAsignacion.Vigente, "control: el pase Inbound perdió por la versión y se deshizo entero");
    }

    /// <summary>
    /// Dentro de un mismo servicio, un conflicto de versión en una operación vencida no deja abiertas las demás
    /// asignaciones vencidas de su Tenant propietario: la otra cartera se cierra y su fila heredada se retira en este
    /// ciclo. La operación que chocó y su cartera quedan como estaban, las dos, y las cierra el ciclo siguiente. La que
    /// choca es la primera que se intenta.
    /// </summary>
    [Fact]
    public async Task Un_conflicto_en_una_operacion_Outbound_no_impide_cerrar_las_demas_vencidas_del_mismo_servicio()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var operadorExterno = new Tenant("Operador CAE externo del cierre por unidades", PerfilVocabularioTenant.Consultora);
        var propietario = new Tenant("Propietario con dos operaciones Outbound", PerfilVocabularioTenant.ClienteDirecto);
        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(operadorExterno, propietario);
            await propietarioBd.SaveChangesAsync();
        }

        var cliente = await SembrarClienteAsync(arnes.CadenaPropietario, propietario.Id, "B10380228");
        var deLaQueChoca = Guid.NewGuid();
        var titular = Guid.NewGuid();
        var vinculo = new DelegacionTenant(operadorExterno.Id, propietario.Id);

        var queChoca = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(cliente),
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var viva = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var carteraDeLaQueChoca = AsignacionCartera.Externa(
            queChoca, deLaQueChoca, Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var carteraQueCaduca = AsignacionCartera.Externa(
            viva, titular, Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.DelegacionesTenant.Add(vinculo);
            OperacionExternaAmparada.Agregar(propietarioBd, queChoca, vinculo);
            OperacionExternaAmparada.Agregar(propietarioBd, viva, vinculo);
            // Se emite sin fecha de fin para que su cartera nazca bajo una operación vigente.
            propietarioBd.Entry(queChoca).Property(o => o.VigenciaHasta).CurrentValue = ahora.AddHours(-2);
            propietarioBd.AsignacionesCartera.AddRange(carteraDeLaQueChoca, carteraQueCaduca);
            propietarioBd.AsignacionesOperadorDelegadoConRevocadas.AddRange(
                new AsignacionOperadorDelegado(vinculo.Id, deLaQueChoca, Roles.GestorCae),
                new AsignacionOperadorDelegado(vinculo.Id, titular, Roles.GestorCae));
            await propietarioBd.SaveChangesAsync();
        }

        async Task<EstadoAsignacion> EstadoDe(AsignacionCartera cartera)
        {
            await using var lectura = CrearContextoPropietario(arnes.CadenaPropietario);
            return await lectura.AsignacionesCartera.Where(c => c.Id == cartera.Id).Select(c => c.Estado).SingleAsync();
        }

        async Task<List<Guid>> FilasHeredadasAsync()
        {
            await using var lectura = CrearContextoPropietario(arnes.CadenaPropietario);
            return await lectura.AsignacionesOperadorDelegadoConRevocadas.IgnoreQueryFilters()
                .Select(f => f.UsuarioId).ToListAsync();
        }

        var conflicto = new ConflictoDeVersionEnServicio(arnes.CadenaPropietario, ServicioCae.Outbound);
        await using (var pase = CrearContextoPropietario(arnes.CadenaPropietario, conflicto))
        {
            var ciclo = () => ExpiracionAsignacionesHostedService.ProcesarParaPruebasAsync(
                pase, NullLogger<ExpiracionAsignacionesHostedService>.Instance, CancellationToken.None);

            (await ciclo.Should().ThrowAsync<AggregateException>("el job informa de la unidad que falló"))
                .Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<DbUpdateConcurrencyException>();
        }

        conflicto.Provocado.Should().BeTrue("precondición: el cierre de la operación chocó con el cambio simultáneo");
        (await EstadoDe(carteraQueCaduca)).Should().Be(EstadoAsignacion.Cerrada, "el conflicto es de otra unidad");
        (await EstadoDe(carteraDeLaQueChoca)).Should().Be(EstadoAsignacion.Vigente,
            "la operación que chocó y su cartera se cierran juntas o no se cierran");
        (await FilasHeredadasAsync()).Should().Contain(deLaQueChoca).And.NotContain(titular);

        await using (var siguiente = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            await ExpiracionAsignacionesHostedService.ProcesarParaPruebasAsync(
                siguiente, NullLogger<ExpiracionAsignacionesHostedService>.Instance, CancellationToken.None);
        }

        (await EstadoDe(carteraDeLaQueChoca)).Should().Be(EstadoAsignacion.Cerrada, "el ciclo siguiente la cierra con su operación");
        (await FilasHeredadasAsync()).Should().NotContain(deLaQueChoca);
    }

    /// <summary>
    /// Una operación que se prorroga entre el listado y su turno sigue vigente, pero su cartera vencida por fecha propia
    /// se cierra en este mismo ciclo y se lleva su fila heredada.
    /// </summary>
    [Fact]
    public async Task Una_operacion_prorrogada_durante_el_pase_sigue_viva_y_su_cartera_vencida_se_cierra()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var operadorExterno = new Tenant("Operador CAE externo de la prórroga", PerfilVocabularioTenant.Consultora);
        var propietario = new Tenant("Propietario con una operación prorrogada", PerfilVocabularioTenant.ClienteDirecto);
        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(operadorExterno, propietario);
            await propietarioBd.SaveChangesAsync();
        }

        var cliente = await SembrarClienteAsync(arnes.CadenaPropietario, propietario.Id, "B10380228");
        var titular = Guid.NewGuid();
        var vinculo = new DelegacionTenant(operadorExterno.Id, propietario.Id);
        var primera = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.DeRelacionCliente(cliente),
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var prorrogada = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var vencida = AsignacionCartera.Externa(
            prorrogada, titular, Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.DelegacionesTenant.Add(vinculo);
            OperacionExternaAmparada.Agregar(propietarioBd, primera, vinculo);
            OperacionExternaAmparada.Agregar(propietarioBd, prorrogada, vinculo);
            // La que vence antes va primero: su guardado es el momento en que se prorroga la otra.
            propietarioBd.Entry(primera).Property(o => o.VigenciaHasta).CurrentValue = ahora.AddHours(-2);
            propietarioBd.Entry(prorrogada).Property(o => o.VigenciaHasta).CurrentValue = ahora.AddHours(-1);
            propietarioBd.AsignacionesCartera.Add(vencida);
            propietarioBd.AsignacionesOperadorDelegadoConRevocadas.Add(
                new AsignacionOperadorDelegado(vinculo.Id, titular, Roles.GestorCae));
            await propietarioBd.SaveChangesAsync();
        }

        var prorroga = new ProrrogaAlCerrarOtra(arnes.CadenaPropietario, primera.Id, prorrogada.Id, ahora.AddDays(1));
        await using (var pase = CrearContextoPropietario(arnes.CadenaPropietario, prorroga))
        {
            await ExpiracionAsignacionesHostedService.ProcesarParaPruebasAsync(
                pase, NullLogger<ExpiracionAsignacionesHostedService>.Instance, CancellationToken.None);
        }

        prorroga.Hecha.Should().BeTrue("precondición: la prórroga cayó entre el listado y el turno de la operación");
        await using var lectura = CrearContextoPropietario(arnes.CadenaPropietario);
        (await lectura.AsignacionesOperacion.SingleAsync(o => o.Id == primera.Id)).Estado.Should().Be(EstadoAsignacion.Cerrada);
        (await lectura.AsignacionesOperacion.SingleAsync(o => o.Id == prorrogada.Id)).Estado.Should().Be(EstadoAsignacion.Vigente);
        (await lectura.AsignacionesCartera.SingleAsync(c => c.Id == vencida.Id)).Estado.Should().Be(EstadoAsignacion.Cerrada);
        (await lectura.AsignacionesOperadorDelegadoConRevocadas.IgnoreQueryFilters().Select(f => f.UsuarioId).ToListAsync())
            .Should().NotContain(titular);
    }

    /// <summary>
    /// La otra mitad de la separación por servicio (revisión puente de la ronda 6): si el pase que cae es el de
    /// Outbound, el de Inbound confirma igual, y no se activa ninguna programada de Outbound. Con el cierre caído, la
    /// operación Outbound vencida sigue figurando vigente, y activar la cartera programada bajo ella le daría acceso
    /// sin nada que lo ampare.
    /// </summary>
    [Fact]
    public async Task Si_cae_el_pase_Outbound_el_Inbound_confirma_y_no_se_activa_ninguna_programada_de_Outbound()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var operadorExterno = new Tenant("Operador CAE externo del conflicto Outbound", PerfilVocabularioTenant.Consultora);
        var propietario = new Tenant("Propietario con Outbound en conflicto", PerfilVocabularioTenant.ClienteDirecto);

        var outboundVencida = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);
        var inboundVencida = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);
        var programadaBajoLaVencida = AsignacionCartera.Externa(
            outboundVencida, Guid.NewGuid(), Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: ahora.AddHours(-2), vigenciaHasta: null, ahora: hace3h);
        programadaBajoLaVencida.Estado.Should().Be(EstadoAsignacion.Programada, "precondición de la siembra");

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(operadorExterno, propietario);
            propietarioBd.AsignacionesOperacion.AddRange(outboundVencida, inboundVencida);
            propietarioBd.AsignacionesCartera.Add(programadaBajoLaVencida);
            await propietarioBd.SaveChangesAsync();
        }

        var conflicto = new ConflictoDeVersionEnServicio(arnes.CadenaPropietario, ServicioCae.Outbound);
        await using var pase = CrearContextoPropietario(arnes.CadenaPropietario, conflicto);

        var ciclo = () => ExpiracionAsignacionesHostedService.ProcesarParaPruebasAsync(
            pase, NullLogger<ExpiracionAsignacionesHostedService>.Instance, CancellationToken.None);

        (await ciclo.Should().ThrowAsync<AggregateException>())
            .Which.InnerExceptions.Should().ContainSingle().Which.Should().BeOfType<DbUpdateConcurrencyException>();
        conflicto.Provocado.Should().BeTrue("precondición: el guardado del pase Outbound chocó con el cambio concurrente");

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario);
        (await verificacion.AsignacionesOperacion.AsNoTracking().SingleAsync(o => o.Id == inboundVencida.Id))
            .Estado.Should().Be(EstadoAsignacion.Cerrada, "el fallo del pase Outbound no impide cerrar la Inbound");
        (await verificacion.AsignacionesOperacion.AsNoTracking().SingleAsync(o => o.Id == outboundVencida.Id))
            .Estado.Should().Be(EstadoAsignacion.Vigente, "control: el pase Outbound perdió por la versión y se deshizo");
        (await verificacion.AsignacionesCartera.AsNoTracking().SingleAsync(c => c.Id == programadaBajoLaVencida.Id))
            .Estado.Should().Be(EstadoAsignacion.Programada,
                "sin el cierre de Outbound confirmado no se activa nada de Outbound: la operación vencida aún figura vigente");
    }

    /// <summary>
    /// Medio previo de la PR #2215: la activación de Outbound no espera al cierre de Inbound. Cada servicio activa sus
    /// programadas justo después de confirmar su propio cierre, así que cuando el pase Inbound guarda el cierre de su
    /// operación vencida, la cartera programada de Outbound ya está activada y confirmada. Antes las dos activaciones
    /// iban al final de los dos cierres, y un pase Inbound lento, en reintentos o cancelado retrasaba la de Outbound.
    /// </summary>
    [Fact]
    public async Task La_activacion_de_Outbound_no_espera_al_cierre_de_Inbound()
    {
        await using var arnes = await ArnesDeArranqueRuntime.CrearAsync(datosDePruebaActivos: false);

        var ahora = DateTime.UtcNow;
        var hace3h = ahora.AddHours(-3);
        var operadorExterno = new Tenant("Operador CAE externo del orden de activación", PerfilVocabularioTenant.Consultora);
        var propietario = new Tenant("Propietario con Outbound programada e Inbound vencida", PerfilVocabularioTenant.ClienteDirecto);

        var outbound = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Outbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: null, ahora: hace3h);
        var inboundVencida = AsignacionOperacion.Externa(
            propietario.Id, operadorExterno.Id, ServicioCae.Inbound, AmbitoAsignacion.Universal,
            vigenciaDesde: hace3h, vigenciaHasta: ahora.AddHours(-1), ahora: hace3h);
        var programadaOutbound = AsignacionCartera.Externa(
            outbound, Guid.NewGuid(), Roles.GestorCae, AmbitoAsignacion.Universal,
            vigenciaDesde: ahora.AddHours(-2), vigenciaHasta: null, ahora: hace3h);
        programadaOutbound.Estado.Should().Be(EstadoAsignacion.Programada, "precondición de la siembra");

        await using (var propietarioBd = CrearContextoPropietario(arnes.CadenaPropietario))
        {
            propietarioBd.Tenants.AddRange(operadorExterno, propietario);
            propietarioBd.AsignacionesOperacion.AddRange(outbound, inboundVencida);
            propietarioBd.AsignacionesCartera.Add(programadaOutbound);
            await propietarioBd.SaveChangesAsync();
        }

        var observador = new EstadoDeCarteraAlCerrarServicio(arnes.CadenaPropietario, ServicioCae.Inbound, programadaOutbound.Id);
        await using var pase = CrearContextoPropietario(arnes.CadenaPropietario, observador);

        await ExpiracionAsignacionesHostedService.ProcesarParaPruebasAsync(
            pase, NullLogger<ExpiracionAsignacionesHostedService>.Instance, CancellationToken.None);

        observador.EstadoObservado.Should().NotBeNull("precondición: el pase Inbound guardó el cierre de su operación vencida");
        observador.EstadoObservado.Should().Be(EstadoAsignacion.Vigente,
            "la programada de Outbound se activa y confirma antes de que el pase Inbound cierre nada");

        await using var verificacion = CrearContextoPropietario(arnes.CadenaPropietario);
        (await verificacion.AsignacionesOperacion.AsNoTracking().SingleAsync(o => o.Id == inboundVencida.Id))
            .Estado.Should().Be(EstadoAsignacion.Cerrada, "control: el pase Inbound cierra igual");
    }

    /// <summary>
    /// Lee desde otra conexión, en el primer guardado que cierra una Asignación de Operación del servicio dado, el
    /// estado confirmado de una cartera: lo que el resto del sistema ve en ese instante.
    /// </summary>
    private sealed class EstadoDeCarteraAlCerrarServicio(string cadenaPropietario, ServicioCae servicio, Guid carteraId)
        : SaveChangesInterceptor
    {
        public EstadoAsignacion? EstadoObservado { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var cierra = eventData.Context!.ChangeTracker.Entries<AsignacionOperacion>()
                .Any(e => e.State == EntityState.Modified
                          && e.Entity.Servicio == servicio
                          && e.Entity.Estado == EstadoAsignacion.Cerrada);
            if (EstadoObservado is null && cierra)
            {
                await using var otra = CrearContextoPropietario(cadenaPropietario);
                EstadoObservado = await otra.AsignacionesCartera.AsNoTracking()
                    .Where(c => c.Id == carteraId).Select(c => c.Estado).SingleAsync(cancellationToken);
            }

            return result;
        }
    }

    /// <summary>
    /// Provoca un conflicto de versión real en el primer guardado que cierra una Asignación de Operación del servicio
    /// dado: antes de que el job emita su UPDATE, otra conexión le renueva la versión.
    /// </summary>
    private sealed class ConflictoDeVersionEnServicio(string cadenaPropietario, ServicioCae servicio) : SaveChangesInterceptor
    {
        public bool Provocado { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var objetivo = eventData.Context!.ChangeTracker.Entries<AsignacionOperacion>()
                .FirstOrDefault(e => e.State == EntityState.Modified && e.Entity.Servicio == servicio);
            if (!Provocado && objetivo is not null)
            {
                Provocado = true;
                await using var otra = CrearContextoPropietario(cadenaPropietario);
                await otra.AsignacionesOperacion.Where(o => o.Id == objetivo.Entity.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.Version, Guid.NewGuid()), cancellationToken);
            }

            return result;
        }
    }

    /// <summary>Al guardar el cierre de una operación, otra conexión prorroga una segunda.</summary>
    private sealed class ProrrogaAlCerrarOtra(
        string cadenaPropietario, Guid alCerrar, Guid prorrogada, DateTime hasta) : SaveChangesInterceptor
    {
        public bool Hecha { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Hecha && eventData.Context!.ChangeTracker.Entries<AsignacionOperacion>()
                    .Any(e => e.State == EntityState.Modified && e.Entity.Id == alCerrar))
            {
                await using var otra = CrearContextoPropietario(cadenaPropietario);
                Hecha = await otra.AsignacionesOperacion.Where(o => o.Id == prorrogada)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.VigenciaHasta, hasta), cancellationToken) == 1;
            }

            return result;
        }
    }

    /// <summary>Intenta, desde una conexión nueva, el candado de cartera de <paramref name="usuarioId"/> con la clave de <c>BloqueoCarteraUsuario</c>.</summary>
    private static async Task<bool> OtraConexionConsigueElCandadoAsync(string cadena, Guid usuarioId)
    {
        await using var conexion = new Npgsql.NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = new Npgsql.NpgsqlCommand(
            "SELECT pg_try_advisory_xact_lock(hashtextextended(@clave, 0))", conexion);
        comando.Parameters.AddWithValue("clave", "app.cartera_de_usuario:" + usuarioId);
        return (bool)(await comando.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Una Empresa cliente del Tenant propietario, sembrada como propietario de la base con el sellado de
    /// Tenant, que es quien le pone el <c>TenantId</c>. Devuelve su Id.
    /// </summary>
    private static async Task<Guid> SembrarClienteAsync(string cadenaPropietario, Guid tenantPropietarioId, string cif)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = tenantPropietarioId };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadenaPropietario, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(new TenantSelladoInterceptor(tenantActual))
            .Options;

        await using var contexto = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
        var cliente = Empresa.CrearComoCliente($"Cliente acotado {cif}", cif, esCritico: false, notas: null, ejecutivoUsuarioId: null);
        contexto.Empresas.Add(cliente);
        await contexto.SaveChangesAsync();
        return cliente.Id;
    }

    /// <summary>
    /// Contexto como propietario de la base, sin interceptores: siembra y lectura
    /// de verificación con visión global, fuera de la política.
    /// </summary>
    private static CaeManagerDbContext CrearContextoPropietario(
        string cadenaPropietario, params IInterceptor[] interceptores)
    {
        var tenantActual = new TenantActualAmbiental { TenantId = null };
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql(cadenaPropietario, npgsql => npgsql.MigrationsAssembly("CaeManager.Migrations.PostgreSQL"))
            .AddInterceptors(interceptores)
            .Options;

        return new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(), tenantActual);
    }

    private sealed class LiderSiempre : IEleccionLiderService
    {
        public async Task<bool> IntentarEjecutarComoLiderAsync(
            string clave, Func<CancellationToken, Task> trabajo, CancellationToken cancellationToken)
        {
            await trabajo(cancellationToken);
            return true;
        }
    }
}
