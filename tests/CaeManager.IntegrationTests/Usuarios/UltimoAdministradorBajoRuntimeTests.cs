using CaeManager.Application.Common;
using CaeManager.Application.Integraciones;
using CaeManager.Application.Integraciones.Commands.FijarResponsableBuzon;
using CaeManager.Application.Usuarios;
using CaeManager.Application.Usuarios.Commands.EditarUsuario;
using CaeManager.Application.Usuarios.Commands.EliminarUsuarioPendiente;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Common;
using CaeManager.Domain.Integraciones;
using CaeManager.Infrastructure.Autorizacion;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Usuarios;

/// <summary>
/// La regla «un Tenant no se queda sin Administrador» (decisión del 2026-10-30) y la atomicidad
/// de la rotación del sello con el cambio de rol, contra PostgreSQL real con el rol
/// <c>cae_app_runtime</c> (<see cref="ArnesDeArranqueRuntime"/>). Las ramas de cada Command están
/// en <c>GestionCuentasCommandsTests</c> (Application) con un doble; aquí se mide lo que el doble
/// no puede decir: quién cuenta como Administrador bajo RLS, que el candado es el mismo que toman
/// los triggers de alta y que dos retiradas a la vez no dejan el Tenant sin ninguno.
/// </summary>
public class UltimoAdministradorBajoRuntimeTests
{
    private static readonly Guid TenantA = TenantSeedData.IdPorDefecto;
    private const string Contrasena = "Arnes#2026Seguro";

    [Fact]
    public async Task Una_cuenta_sin_activar_cuenta_como_Administrador_y_una_desactivada_no()
    {
        var actorId = Guid.NewGuid();
        var pendienteA = Guid.NewGuid();
        var pendienteB = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(actorId);
        await CrearCuentaAsync(arnes, pendienteA, "pendiente-a@caemanager.local", null, Roles.Administrador);
        await CrearCuentaAsync(arnes, pendienteB, "pendiente-b@caemanager.local", null, Roles.Administrador);

        (await EsElUltimoAsync(arnes, TenantA, pendienteA)).Should().BeFalse("la otra cuenta sigue sin activar, pero cuenta");

        await DesactivarAsync(arnes, pendienteB);

        (await EsElUltimoAsync(arnes, TenantA, pendienteA)).Should().BeTrue("la desactivada no sostiene el Tenant");
        (await EsElUltimoAsync(arnes, TenantA, pendienteB)).Should().BeFalse("la desactivada ya no es Administrador de nadie");
    }

    [Fact]
    public async Task Otro_rol_y_otro_Tenant_no_cuentan_como_Administrador_del_Tenant()
    {
        var actorId = Guid.NewGuid();
        var administradorId = Guid.NewGuid();
        var gestoraId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(actorId);
        await CrearCuentaAsync(arnes, administradorId, "admin@caemanager.local", Contrasena, Roles.Administrador);
        await CrearCuentaAsync(arnes, gestoraId, "gestora@caemanager.local", Contrasena, Roles.GestorCae);

        (await EsElUltimoAsync(arnes, TenantA, administradorId)).Should().BeTrue("un Gestor CAE no es Administrador");
        (await EsElUltimoAsync(arnes, TenantA, gestoraId)).Should().BeFalse("un Gestor CAE no es el último de nada");
        (await EsElUltimoAsync(arnes, Guid.NewGuid(), administradorId)).Should().BeFalse(
            "en otro Tenant no es Administrador");
    }

    [Fact]
    public async Task Eliminar_al_ultimo_Administrador_sin_activar_se_rechaza_y_la_cuenta_sigue()
    {
        var actorId = Guid.NewGuid();
        var pendienteId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(actorId);
        await CrearCuentaAsync(arnes, pendienteId, "pendiente@caemanager.local", null, Roles.Administrador);

        var resultado = await EliminarAsync(arnes, pendienteId);

        resultado.EsFallido.Should().BeTrue();
        resultado.Error.Codigo.Should().Be(AutoridadSobreCuentas.UltimoAdministrador.Codigo);
        (await ExisteAsync(arnes.CadenaPropietario, pendienteId)).Should().BeTrue();
    }

    [Fact]
    public async Task Si_queda_otro_Administrador_la_cuenta_sin_activar_se_elimina()
    {
        var actorId = Guid.NewGuid();
        var pendienteId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(actorId);
        await CrearCuentaAsync(arnes, Guid.NewGuid(), "admin@caemanager.local", Contrasena, Roles.Administrador);
        await CrearCuentaAsync(arnes, pendienteId, "pendiente@caemanager.local", null, Roles.Administrador);

        var resultado = await EliminarAsync(arnes, pendienteId);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        (await ExisteAsync(arnes.CadenaPropietario, pendienteId)).Should().BeFalse();
    }

    [Fact]
    public async Task Dos_retiradas_a_la_vez_dejan_al_menos_un_Administrador()
    {
        var actorId = Guid.NewGuid();
        var pendienteA = Guid.NewGuid();
        var pendienteB = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(actorId);
        await CrearCuentaAsync(arnes, pendienteA, "pendiente-a@caemanager.local", null, Roles.Administrador);
        await CrearCuentaAsync(arnes, pendienteB, "pendiente-b@caemanager.local", null, Roles.Administrador);

        // Las dos arrancan contra un candado ya tomado, y solo se suelta con ambas esperando: sin
        // este orden, la primera podría terminar antes de que empezara la segunda y el test
        // pasaría también sin candado.
        await using var propietario = new NpgsqlConnection(arnes.CadenaPropietario);
        await propietario.OpenAsync();
        await using var retenedor = await propietario.BeginTransactionAsync();
        await using (var tomar = new NpgsqlCommand(
            "SELECT public.app_bloquear_administradores_de_tenant(@t);", propietario, retenedor))
        {
            tomar.Parameters.AddWithValue("t", TenantA);
            await tomar.ExecuteNonQueryAsync();
        }

        var retiradas = new[]
        {
            Task.Run(() => EliminarAsync(arnes, pendienteA)),
            Task.Run(() => EliminarAsync(arnes, pendienteB)),
        };
        await EsperarEsperasDeCandadoAsync(arnes.CadenaPropietario, 2);
        await retenedor.CommitAsync();
        var resultados = await Task.WhenAll(retiradas);

        resultados.Count(r => r.EsExitoso).Should().Be(1, "cada retirada ve lo que confirmó la otra");
        resultados.Single(r => r.EsFallido).Error.Codigo.Should().Be(AutoridadSobreCuentas.UltimoAdministrador.Codigo);
        var quedan = new[]
        {
            await ExisteAsync(arnes.CadenaPropietario, pendienteA),
            await ExisteAsync(arnes.CadenaPropietario, pendienteB),
        };
        quedan.Count(existe => existe).Should().Be(1);
    }

    [Fact]
    public async Task Degradar_al_ultimo_Administrador_no_toca_ni_sus_datos_ni_su_permiso_ni_su_rol()
    {
        var administradorId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        await CrearCuentaAsync(arnes, administradorId, "admin@caemanager.local", Contrasena, Roles.Administrador,
            permisoConsultarAccesoDocumentosSensibles: true);

        var resultado = await EditarAsync(arnes, administradorId, "Nombre nuevo", Roles.GestorCae);

        resultado.Error.Codigo.Should().Be(AutoridadSobreCuentas.UltimoAdministrador.Codigo);
        (await LeerNombreAsync(arnes.CadenaPropietario, administradorId)).Should().Be("admin@caemanager.local");
        (await LeerRolesAsync(arnes.CadenaPropietario, administradorId)).Should().Equal(Roles.Administrador);
        using var lectura = arnes.Servicios.CreateScope();
        var cuenta = await lectura.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .FindByIdAsync(administradorId.ToString());
        cuenta!.PermisoConsultarAccesoDocumentosSensibles.Should().BeTrue("la degradación denegada debe conservar el permiso sensible");
    }

    [Fact]
    public async Task Degradar_con_otro_Administrador_guarda_datos_y_rol_en_la_misma_transaccion()
    {
        var administradorId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        await CrearCuentaAsync(arnes, Guid.NewGuid(), "otro@caemanager.local", Contrasena, Roles.Administrador);
        await CrearCuentaAsync(arnes, administradorId, "admin@caemanager.local", Contrasena, Roles.Administrador);

        var resultado = await EditarAsync(arnes, administradorId, "Nombre nuevo", Roles.GestorCae);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        (await LeerNombreAsync(arnes.CadenaPropietario, administradorId)).Should().Be("Nombre nuevo");
        (await LeerRolesAsync(arnes.CadenaPropietario, administradorId)).Should().Equal(Roles.GestorCae);
    }

    [Fact]
    public async Task Identity_no_sustituye_la_version_recibida_al_recargar_una_cuenta_pendiente()
    {
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        var id = Guid.NewGuid();
        await CrearCuentaAsync(arnes, id, "pendiente@caemanager.local", null, Roles.GestorCae);
        using var ambito = arnes.Servicios.CreateScope();
        var cuentas = Puerto(ambito.ServiceProvider);
        var anterior = (await cuentas.ObtenerAsync(id))!;
        (await EditarAsync(arnes, id, "Vigente", Roles.GestorCae)).EsExitoso.Should().BeTrue();
        var actual = await LeerCuentaAsync(arnes, id);
        actual.Version.Should().NotBe(anterior.Version);

        var datos = new DatosCuentaUsuario("Anterior", null, null, false);
        (await cuentas.ActualizarDatosAsync(id, datos, anterior.Version)).Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        (await cuentas.CambiarRolAsync(id, Roles.Consulta, anterior.Version)).Desenlace.Should().Be(DesenlaceCambioRol.CuentaModificada);
        (await cuentas.AsignarRolAsync(id, Roles.Consulta, anterior.Version)).Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        (await cuentas.EliminarAsync(id, anterior.Version)).Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        var intacta = await LeerCuentaAsync(arnes, id);
        intacta.Version.Should().Be(actual.Version);
        intacta.NombreCompleto.Should().Be("Vigente");
        intacta.Roles.Should().Equal(Roles.GestorCae);
    }

    [Theory]
    [InlineData(Roles.GestorCae, Roles.Administrador, false, false)]
    [InlineData(Roles.Administrador, Roles.GestorCae, true, false)]
    [InlineData(Roles.Administrador, Roles.Administrador, true, false)]
    [InlineData(Roles.GestorCae, Roles.GestorCae, false, true)]
    public async Task Una_ficha_anterior_no_revierte_el_rol_el_permiso_ni_el_equipo(
        string inicial, string vigente, bool permisoInicial, bool conEquipo)
    {
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        var id = Guid.NewGuid();
        await CrearCuentaAsync(arnes, Guid.NewGuid(), "otro@caemanager.local", Contrasena, Roles.Administrador);
        await CrearCuentaAsync(arnes, id, "cuenta@caemanager.local", Contrasena, inicial,
            permisoConsultarAccesoDocumentosSensibles: permisoInicial);
        if (conEquipo)
        {
            var coordinador = Guid.NewGuid();
            await CrearCuentaAsync(arnes, coordinador, "equipo@caemanager.local", Contrasena, Roles.CoordinadorCae);
            (await GuardarFichaAsync(arnes, new EditarUsuarioCommand(id, "Cuenta", inicial, coordinador, null,
                false, (await LeerCuentaAsync(arnes, id)).Version))).EsExitoso.Should().BeTrue();
        }

        var vista = await LeerCuentaAsync(arnes, id);
        vista.Roles.Should().Equal(inicial);
        vista.PermisoConsultarAccesoDocumentosSensibles.Should().Be(permisoInicial);
        vista.CoordinadorUsuarioId.HasValue.Should().Be(conEquipo);
        var anterior = new EditarUsuarioCommand(id, "Nombre de la ficha antigua", inicial,
            vista.CoordinadorUsuarioId, null, permisoInicial, vista.Version);

        (await EditarAsync(arnes, id, "Confirmado", vigente)).EsExitoso.Should().BeTrue();
        var confirmada = await LeerCuentaAsync(arnes, id);
        confirmada.Version.Should().NotBe(vista.Version);
        confirmada.Roles.Should().Equal(vigente);
        confirmada.PermisoConsultarAccesoDocumentosSensibles.Should().BeFalse();
        confirmada.CoordinadorUsuarioId.Should().BeNull();

        var rechazo = await GuardarFichaAsync(arnes, anterior);
        rechazo.EsFallido.Should().BeTrue();
        rechazo.Error.Codigo.Should().Be("Usuarios.CuentaModificada");
        var final = await LeerCuentaAsync(arnes, id);
        final.Version.Should().Be(confirmada.Version);
        final.NombreCompleto.Should().Be("Confirmado");
        final.Roles.Should().Equal(vigente);
        final.PermisoConsultarAccesoDocumentosSensibles.Should().BeFalse();
        final.CoordinadorUsuarioId.Should().BeNull();

        // Con la versión vigente sí se admite la misma petición, incluso la degradación.
        (await GuardarFichaAsync(arnes, anterior with { Version = final.Version })).EsExitoso.Should().BeTrue();
        var actualizada = await LeerCuentaAsync(arnes, id);
        actualizada.NombreCompleto.Should().Be(anterior.NombreCompleto);
        actualizada.Roles.Should().Equal(inicial);
        actualizada.PermisoConsultarAccesoDocumentosSensibles.Should().Be(permisoInicial);
        actualizada.CoordinadorUsuarioId.Should().Be(vista.CoordinadorUsuarioId);
    }

    [Fact]
    public async Task Dar_el_rol_de_Administrador_no_se_repite_sobre_una_degradacion_posterior_si_se_pierde_la_respuesta()
    {
        var cuentaId = Guid.NewGuid();
        var armada = false;
        ArnesDeArranqueRuntime? arnes = null;
        var perdida = new PerdidaDeRespuestaDelCommit(
            async () => (await EditarAsync(arnes!, cuentaId, "Cuenta", Roles.GestorCae)).EsExitoso.Should().BeTrue(),
            cuando: _ => armada);
        await using var propio = arnes = await CrearArnesAsync(Guid.NewGuid(), perdida);
        await CrearCuentaAsync(arnes, Guid.NewGuid(), "otro@caemanager.local", Contrasena, Roles.Administrador);
        await CrearCuentaAsync(arnes, cuentaId, "cuenta@caemanager.local", Contrasena, Roles.GestorCae);
        armada = true;

        var resultado = await EditarAsync(arnes, cuentaId, "Cuenta", Roles.Administrador);

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        perdida.IntercaladaTerminada.Should().BeTrue();
        (await LeerRolesAsync(arnes.CadenaPropietario, cuentaId)).Should().Equal([Roles.GestorCae], "la degradación posterior se conserva");
    }

    /// <summary>
    /// Un guardado sin transacción explícita lo repite EF, y la fila de auditoría, con su mismo Id, choca y lo deshace.
    /// </summary>
    [Fact]
    public async Task Un_guardado_sin_transaccion_propia_no_se_repite_sobre_un_borrado_posterior()
    {
        var armada = false;
        ArnesDeArranqueRuntime? arnes = null;
        var perdida = new PerdidaDeRespuestaDelCommit(async () =>
        {
            await using var c = new NpgsqlConnection(arnes!.CadenaPropietario);
            await c.OpenAsync();
            await using var borrar = new NpgsqlCommand("DELETE FROM \"ConexionesIntegracion\"", c);
            (await borrar.ExecuteNonQueryAsync()).Should().Be(1);
        }, cuando: _ => armada);
        await using var propio = arnes = await CrearArnesAsync(Guid.NewGuid(), perdida);
        armada = true;
        var guardar = () => CrearBuzonAsync(arnes);
        var error = (await guardar.Should().ThrowAsync<DbUpdateException>()).Which;
        perdida.IntercaladaTerminada.Should().BeTrue();
        ((PostgresException)error.InnerException!).SqlState.Should().Be("23505");
        ((PostgresException)error.InnerException!).ConstraintName.Should().StartWith("RegistrosAuditoria_p");
        await using var l = new NpgsqlConnection(arnes.CadenaPropietario);
        await l.OpenAsync();
        await using var contar = new NpgsqlCommand("SELECT count(*) FROM \"ConexionesIntegracion\"", l);
        (await contar.ExecuteScalarAsync()).Should().Be(0L);
    }

    /// <summary>
    /// El runtime no tiene EXECUTE sobre <c>app_bloquear_administradores_de_tenant</c> y repite su
    /// clave en C#: si se separaran, las retiradas dejarían de serializarse con las altas sin que
    /// nada fallara. Aquí la función, como propietario, choca con el candado que tomó el runtime.
    /// </summary>
    [Fact]
    public async Task El_candado_del_runtime_es_el_de_la_funcion_de_los_triggers()
    {
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        var estadoDentro = (string?)null;

        var resultado = await new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()).EjecutarAsync(async ct =>
        {
            await Administradores(sp).BloquearAsync(TenantA, ct);
            estadoDentro = await IntentarLaFuncionComoPropietarioAsync(arnes.CadenaPropietario, TenantA);
            return Result.Exito();
        });

        resultado.EsExitoso.Should().BeTrue();
        estadoDentro.Should().Be(PostgresErrorCodes.LockNotAvailable, "mismo candado que la función");
        (await IntentarLaFuncionComoPropietarioAsync(arnes.CadenaPropietario, TenantA)).Should().BeNull(
            "control positivo: terminada la transacción, el candado queda libre");
    }

    /// <summary>
    /// Una transacción de Command abierta dentro de otra (el paso de un plan de Vega que envía
    /// un Command con transacción propia) se une a la de fuera en vez de lanzar por una segunda
    /// BeginTransaction, y no la confirma: la confirma o la deshace quien la abrió.
    /// </summary>
    [Fact]
    public async Task Una_transaccion_de_Command_dentro_de_otra_se_une_a_la_de_fuera()
    {
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var transaccion = new TransaccionDeComando(contexto);
        object? fuera = null;
        object? dentro = null;
        object? alVolver = null;

        var resultado = await transaccion.EjecutarAsync(async ct =>
        {
            fuera = contexto.Database.CurrentTransaction;
            var interno = await transaccion.EjecutarAsync(_ =>
            {
                dentro = contexto.Database.CurrentTransaction;
                return Task.FromResult(Result.Exito());
            }, ct);
            alVolver = contexto.Database.CurrentTransaction;
            return interno;
        });

        resultado.EsExitoso.Should().BeTrue();
        dentro.Should().NotBeNull().And.BeSameAs(fuera);
        alVolver.Should().BeSameAs(fuera, "la de dentro no confirma la de fuera");
        contexto.Database.CurrentTransaction.Should().BeNull("terminada la de fuera, queda confirmada");
    }

    [Fact]
    public async Task El_candado_fuera_de_una_transaccion_se_niega()
    {
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        using var ambito = arnes.Servicios.CreateScope();

        var tomar = () => Administradores(ambito.ServiceProvider).BloquearAsync(TenantA);

        await tomar.Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>
    /// El comentario de <c>CambiarRolAsync</c> dice que el sello nuevo se persiste junto al rol.
    /// Una transacción de Command que falla después de cambiar el rol no deja ni rol nuevo ni sello
    /// nuevo: la cuenta no pierde la sesión por un cambio que no ocurrió.
    /// </summary>
    [Fact]
    public async Task Si_la_transaccion_falla_tras_cambiar_el_rol_no_quedan_ni_el_rol_ni_el_sello()
    {
        var cuentaId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        await CrearCuentaAsync(arnes, cuentaId, "cuenta@caemanager.local", Contrasena, Roles.Administrador);
        var selloAntes = await LeerSelloAsync(arnes.CadenaPropietario, cuentaId);
        var abortada = Error.Crear("Prueba.Abortada", "La transacción se aborta después del cambio.");

        var resultado = await CambiarRolEnTransaccionAsync(arnes, cuentaId, Roles.GestorCae, Result.Fallo(abortada));

        resultado.EsFallido.Should().BeTrue();
        (await LeerSelloAsync(arnes.CadenaPropietario, cuentaId)).Should().Be(selloAntes);
        (await LeerRolesAsync(arnes.CadenaPropietario, cuentaId)).Should().Equal(Roles.Administrador);
    }

    [Fact]
    public async Task Si_la_transaccion_confirma_quedan_el_rol_nuevo_y_el_sello_rotado()
    {
        var cuentaId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(Guid.NewGuid());
        await CrearCuentaAsync(arnes, cuentaId, "cuenta@caemanager.local", Contrasena, Roles.Administrador);
        var selloAntes = await LeerSelloAsync(arnes.CadenaPropietario, cuentaId);

        var resultado = await CambiarRolEnTransaccionAsync(arnes, cuentaId, Roles.GestorCae, Result.Exito());

        resultado.EsExitoso.Should().BeTrue(resultado.EsFallido ? resultado.Error.Mensaje : "");
        (await LeerSelloAsync(arnes.CadenaPropietario, cuentaId)).Should().NotBe(selloAntes);
        (await LeerRolesAsync(arnes.CadenaPropietario, cuentaId)).Should().Equal(Roles.GestorCae);
    }

    /// <summary>
    /// El entrelazado que describe la revisión de Codex: el nombramiento va delante, sin confirmar, cuando la baja hace
    /// su primera comprobación de vínculos. La baja se queda en el candado exclusivo y, al seguir, ve al responsable.
    /// </summary>
    [Fact]
    public async Task La_baja_espera_al_nombramiento_en_curso_y_no_deja_un_responsable_huerfano()
    {
        var actorId = Guid.NewGuid();
        var pendienteId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(actorId);
        await CrearCuentaAsync(arnes, pendienteId, "pendiente@caemanager.local", null, Roles.GestorCae);
        var buzonId = await CrearBuzonAsync(arnes);

        var dentro = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nombramiento = Task.Run(async () =>
        {
            using var ambito = arnes.Servicios.CreateScope();
            var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
            return await new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
            {
                await new BloqueoCarteraUsuario(contexto).BloquearCompartidoAsync([pendienteId], ct);
                (await contexto.ConexionesIntegracion.SingleAsync(c => c.Id == buzonId, ct)).FijarResponsable(pendienteId);
                await contexto.SaveChangesAsync(ct);
                dentro.TrySetResult();
                await soltar.Task;
                return Result.Exito();
            });
        });
        await dentro.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var baja = Task.Run(() => EliminarAsync(arnes, pendienteId));
        try
        {
            await EsperarEsperasDeCandadoAsync(arnes.CadenaPropietario, 1);
        }
        finally
        {
            soltar.TrySetResult();
        }

        (await nombramiento).EsExitoso.Should().BeTrue();
        (await baja).Error.Codigo.Should().Be(EliminarUsuarioPendienteCommandHandler.CarteraVigente.Codigo);
        (await ExisteAsync(arnes.CadenaPropietario, pendienteId)).Should().BeTrue();
        (await LeerResponsableAsync(arnes, buzonId)).Should().Be(pendienteId);
    }

    /// <summary>El orden inverso: la baja ya borró y no ha confirmado; el nombramiento espera y no encuentra la cuenta.</summary>
    [Fact]
    public async Task El_nombramiento_espera_a_la_baja_en_curso_y_ya_no_encuentra_la_cuenta()
    {
        var actorId = Guid.NewGuid();
        var pendienteId = Guid.NewGuid();
        await using var arnes = await CrearArnesAsync(actorId);
        await CrearCuentaAsync(arnes, pendienteId, "pendiente@caemanager.local", null, Roles.GestorCae);
        var buzonId = await CrearBuzonAsync(arnes);

        var dentro = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var soltar = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var baja = Task.Run(async () =>
        {
            using var ambito = arnes.Servicios.CreateScope();
            var sp = ambito.ServiceProvider;
            var contexto = sp.GetRequiredService<CaeManagerDbContext>();
            return await new TransaccionDeComando(contexto).EjecutarAsync(async ct =>
            {
                await new BloqueoCarteraUsuario(contexto).BloquearExclusivoAsync(pendienteId, ct);
                var version = (await Puerto(sp).ObtenerAsync(pendienteId, ct))!.Version;
                var eliminada = await Puerto(sp).EliminarAsync(pendienteId, version, ct);
                dentro.TrySetResult();
                await soltar.Task;
                return eliminada;
            });
        });
        await dentro.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var nombramiento = Task.Run(() => FijarResponsableAsync(arnes, buzonId, pendienteId));
        try
        {
            await EsperarEsperasDeCandadoAsync(arnes.CadenaPropietario, 1);
        }
        finally
        {
            soltar.TrySetResult();
        }

        (await baja).EsExitoso.Should().BeTrue();
        (await nombramiento).Error.Codigo.Should().Be("Integraciones.Buzon.ResponsableNoValido");
        (await LeerResponsableAsync(arnes, buzonId)).Should().BeNull();
    }

    private static async Task<Guid> CrearBuzonAsync(ArnesDeArranqueRuntime arnes)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        var buzon = new ConexionIntegracion("cae@ejemplo.test", "Buzón CAE");
        contexto.ConexionesIntegracion.Add(buzon);
        await contexto.SaveChangesAsync();
        return buzon.Id;
    }

    private static async Task<Guid?> LeerResponsableAsync(ArnesDeArranqueRuntime arnes, Guid buzonId)
    {
        using var ambito = arnes.Servicios.CreateScope();
        return await ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>().ConexionesIntegracion.AsNoTracking()
            .Where(c => c.Id == buzonId).Select(c => c.ResponsableUsuarioId).SingleAsync();
    }

    /// <summary>Por el Command real. El alcance no es lo que se mide aquí; el directorio y el candado, sí.</summary>
    private static async Task<Result> FijarResponsableAsync(ArnesDeArranqueRuntime arnes, Guid buzonId, Guid usuarioId)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        var contexto = sp.GetRequiredService<CaeManagerDbContext>();
        var directorio = Directorio(sp);
        return await new FijarResponsableBuzonCommandHandler(
                new ConexionIntegracionRepository(contexto), new AlcanceDatosServiceFalso(),
                new ResponsableBuzonElegible(directorio, directorio, contexto, contexto, contexto, sp.GetRequiredService<ITenantActual>()),
                sp.GetRequiredService<ICurrentUserService>(), contexto, new TransaccionDeComando(contexto),
                new BloqueoCarteraUsuario(contexto))
            .Handle(new FijarResponsableBuzonCommand(buzonId, usuarioId), default);
    }

    private static Task<ArnesDeArranqueRuntime> CrearArnesAsync(Guid actorId, PerdidaDeRespuestaDelCommit? perdida = null) =>
        ArnesDeArranqueRuntime.CrearAsync(
            datosDePruebaActivos: false,
            tenantActualPersonalizado: new TenantFijo(TenantA),
            actorAuditoriaPersonalizado: new ActorFijo(ActorAuditoria.Normal(actorId)),
            currentUserServicePersonalizado: new UsuarioFijo(actorId, Roles.Administrador, TenantA),
            serviciosAdicionales: perdida is null
                ? null
                : servicios => servicios.ConfigureDbContext<CaeManagerDbContext>(o => o.AddInterceptors(perdida)));

    private static GestionCuentasUsuarioIdentity Puerto(IServiceProvider sp)
    {
        var usuarios = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var contexto = sp.GetRequiredService<CaeManagerDbContext>();
        var puerta = new PuertaAccesoDatos();
        return new GestionCuentasUsuarioIdentity(usuarios, puerta, Directorio(sp), contexto);
    }

    private static DirectorioUsuariosTenant Directorio(IServiceProvider sp)
    {
        var contexto = sp.GetRequiredService<CaeManagerDbContext>();
        return new DirectorioUsuariosTenant(
            sp.GetRequiredService<UserManager<ApplicationUser>>(), contexto,
            sp.GetRequiredService<ITenantActual>(), new PuertaAccesoDatos(), contexto, null!);
    }

    private static AdministradoresDelTenant Administradores(IServiceProvider sp) =>
        new(sp.GetRequiredService<CaeManagerDbContext>(), Directorio(sp));

    private static async Task<bool> EsElUltimoAsync(ArnesDeArranqueRuntime arnes, Guid tenantId, Guid usuarioId)
    {
        using var ambito = arnes.Servicios.CreateScope();
        return await Administradores(ambito.ServiceProvider).EsElUltimoAdministradorAsync(tenantId, usuarioId);
    }

    /// <summary>Por el Command real, en un ámbito propio como cada pulsación de «Eliminar».</summary>
    private static async Task<Result> EliminarAsync(ArnesDeArranqueRuntime arnes, Guid usuarioId)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        return await new EliminarUsuarioPendienteCommandHandler(
                Puerto(sp), sp.GetRequiredService<ICurrentUserService>(), sp.GetRequiredService<ITenantActual>(),
                new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()), Administradores(sp), new BloqueoCarteraUsuario(sp.GetRequiredService<CaeManagerDbContext>()))
            .Handle(new EliminarUsuarioPendienteCommand(usuarioId, (await Puerto(sp).ObtenerAsync(usuarioId))!.Version), default);
    }

    private static async Task<CuentaUsuario> LeerCuentaAsync(ArnesDeArranqueRuntime arnes, Guid usuarioId)
    {
        using var ambito = arnes.Servicios.CreateScope();
        return (await Puerto(ambito.ServiceProvider).ObtenerAsync(usuarioId))!;
    }

    private static async Task<Result> EditarAsync(ArnesDeArranqueRuntime arnes, Guid usuarioId, string nombre, string rol) =>
        await GuardarFichaAsync(arnes, new EditarUsuarioCommand(usuarioId, nombre, rol, null, null, false,
            (await LeerCuentaAsync(arnes, usuarioId)).Version));

    private static async Task<Result> GuardarFichaAsync(ArnesDeArranqueRuntime arnes, EditarUsuarioCommand comando)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        return await new EditarUsuarioCommandHandler(
                Puerto(sp), sp.GetRequiredService<ICurrentUserService>(), sp.GetRequiredService<ITenantActual>(),
                new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()), new SinAsignacionAutomatica(), Administradores(sp),
                new BloqueoCarteraUsuario(sp.GetRequiredService<CaeManagerDbContext>()))
            .Handle(comando, default);
    }

    private static async Task<Result> CambiarRolEnTransaccionAsync(
        ArnesDeArranqueRuntime arnes, Guid usuarioId, string rolNuevo, Result desenlace)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var sp = ambito.ServiceProvider;
        return await new TransaccionDeComando(sp.GetRequiredService<CaeManagerDbContext>()).EjecutarAsync(async ct =>
        {
            var version = (await Puerto(sp).ObtenerAsync(usuarioId, ct))!.Version;
            var cambio = await Puerto(sp).CambiarRolAsync(usuarioId, rolNuevo, version, ct);
            cambio.Desenlace.Should().Be(DesenlaceCambioRol.Cambiado, cambio.MotivoIdentity);
            return desenlace;
        });
    }

    private static async Task DesactivarAsync(ArnesDeArranqueRuntime arnes, Guid usuarioId)
    {
        using var ambito = arnes.Servicios.CreateScope();
        (await Puerto(ambito.ServiceProvider).CambiarActivacionAsync(usuarioId, activar: false)).EsExitoso.Should().BeTrue();
    }

    private static async Task CrearCuentaAsync(
        ArnesDeArranqueRuntime arnes, Guid id, string email, string? contrasena, string rol,
        bool permisoConsultarAccesoDocumentosSensibles = false)
    {
        using var ambito = arnes.Servicios.CreateScope();
        var um = ambito.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var usuario = new ApplicationUser
        {
            Id = id,
            UserName = email,
            Email = email,
            NombreCompleto = email,
            EmailConfirmed = true,
            TenantId = TenantA,
            PermisoConsultarAccesoDocumentosSensibles = permisoConsultarAccesoDocumentosSensibles,
        };

        var alta = contrasena is null ? await um.CreateAsync(usuario) : await um.CreateAsync(usuario, contrasena);
        alta.Succeeded.Should().BeTrue("errores: " + string.Join(", ", alta.Errors.Select(e => e.Code + ":" + e.Description)));
        (await um.AddToRoleAsync(usuario, rol)).Succeeded.Should().BeTrue();
    }

    /// <summary>El código de error de PostgreSQL al chocar con el candado, o null si se obtuvo.</summary>
    private static async Task<string?> IntentarLaFuncionComoPropietarioAsync(string cadena, Guid tenantId)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var transaccion = await conexion.BeginTransactionAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = "SET LOCAL lock_timeout = '500ms'; SELECT public.app_bloquear_administradores_de_tenant(@t);";
        comando.Parameters.AddWithValue("t", tenantId);
        try
        {
            await comando.ExecuteNonQueryAsync();
            return null;
        }
        catch (PostgresException error)
        {
            return error.SqlState;
        }
    }

    /// <summary>Hasta que <paramref name="cuantas"/> sesiones esperan un candado asesor; si no llegan, falla.</summary>
    private static async Task EsperarEsperasDeCandadoAsync(string cadena, int cuantas)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        var limite = DateTime.UtcNow.AddSeconds(30);
        long esperando = 0;
        while (DateTime.UtcNow < limite)
        {
            await using var comando = new NpgsqlCommand(
                "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database());",
                conexion);
            esperando = (long)(await comando.ExecuteScalarAsync())!;
            if (esperando >= cuantas)
                return;
            await Task.Delay(50);
        }

        esperando.Should().BeGreaterThanOrEqualTo(cuantas, "las operaciones en curso tienen que chocar con el candado");
    }

    private static async Task<string> LeerNombreAsync(string cadena, Guid usuarioId)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = @"SELECT ""NombreCompleto"" FROM ""AspNetUsers"" WHERE ""Id"" = @u;";
        comando.Parameters.AddWithValue("u", usuarioId);
        return (string)(await comando.ExecuteScalarAsync())!;
    }

    private static async Task<bool> ExisteAsync(string cadena, Guid usuarioId)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = @"SELECT EXISTS (SELECT 1 FROM ""AspNetUsers"" WHERE ""Id"" = @u);";
        comando.Parameters.AddWithValue("u", usuarioId);
        return (bool)(await comando.ExecuteScalarAsync())!;
    }

    private static async Task<string?> LeerSelloAsync(string cadena, Guid usuarioId)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText = @"SELECT ""SecurityStamp"" FROM ""AspNetUsers"" WHERE ""Id"" = @u;";
        comando.Parameters.AddWithValue("u", usuarioId);
        return (string?)await comando.ExecuteScalarAsync();
    }

    private static async Task<List<string>> LeerRolesAsync(string cadena, Guid usuarioId)
    {
        await using var conexion = new NpgsqlConnection(cadena);
        await conexion.OpenAsync();
        await using var comando = conexion.CreateCommand();
        comando.CommandText =
            @"SELECT r.""Name"" FROM ""AspNetUserRoles"" ur JOIN ""AspNetRoles"" r ON r.""Id"" = ur.""RoleId"" WHERE ur.""UserId"" = @u;";
        comando.Parameters.AddWithValue("u", usuarioId);
        var roles = new List<string>();
        await using var lector = await comando.ExecuteReaderAsync();
        while (await lector.ReadAsync())
            roles.Add(lector.GetString(0));
        return roles;
    }

    private sealed class TenantFijo(Guid tenantId) : ITenantActual
    {
        public Guid? TenantId => AmbitoTenantExplicito.TenantIdActual ?? tenantId;
    }

    private sealed class ActorFijo(ActorAuditoria actor) : IActorAuditoria
    {
        public Task<ActorAuditoria> ObtenerAsync() => Task.FromResult(actor);
        public ActorAuditoria? ObtenerSiYaEstaResuelto() => actor;
    }

    private sealed class UsuarioFijo(Guid usuarioId, string rol, Guid tenantOrigenId) : ICurrentUserService
    {
        public Task<Guid?> ObtenerUsuarioActualIdAsync() => Task.FromResult<Guid?>(usuarioId);
        public Task<string?> ObtenerRolEfectivoAsync() => Task.FromResult<string?>(rol);
        public Task<string?> ObtenerRolOrigenAsync() => Task.FromResult<string?>(rol);
        public Task<Guid?> ObtenerTenantOrigenIdAsync() => Task.FromResult<Guid?>(tenantOrigenId);
        public Task<bool> TieneDobleFactorActivoAsync() => Task.FromResult(true);
    }

    private sealed class SinAsignacionAutomatica : CaeManager.Application.Operaciones.IAsignacionAutomaticaDePrincipal
    {
        public Task<bool> AlAbrirOperacionAsync(CaeManager.Domain.Operaciones.AsignacionOperacion operacion, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> AlPrimerElegibleAsync(Guid usuarioId, Guid operadorTenantId, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
