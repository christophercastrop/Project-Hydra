using System.Security.Cryptography;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.IngresosTec;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.CredencialesAcceso;
using CaeManager.Application.Inbound.CredencialesAcceso.Queries.ObtenerCarnesTec;
using CaeManager.Application.Inbound.InformacionCentro;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.InformacionCentro;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public class AutoridadLecturasTecBajoRuntimeTests : EscenarioAccesoInbound
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Un_contrato_visible_sin_requisitos_identifica_las_asignaciones_sin_abrir_el_plan_a_otro_Tenant_Tec(bool consentido)
    {
        var acceso = await SembrarAccesoAsync(Tce, Tec, "Norte", "Ana");
        await using var origen = Runtime(Tec);
        var pendiente = Trabajador.DeEmpresa(origen.Empresas.Single().Id, "Inés", "Vidal", "87654321X");
        origen.Trabajadores.Add(pendiente);
        await origen.SaveChangesAsync();
        origen.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
            Tce.Id, acceso.Contrato.Id, acceso.Contrato.CentroId, pendiente.Id, Tec.Usuario, DateTime.UtcNow));
        if (consentido)
        {
            origen.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(Tec.Usuario, "v1", DateTime.UtcNow));
            origen.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(Tce.Id, Tec.Usuario, DateTime.UtcNow));
        }
        await origen.SaveChangesAsync();
        foreach (var cuenta in new[] { Tec, OtroTec })
        {
            var sesion = new CurrentUserServiceFalso(cuenta.Usuario, cuenta.Rol, cuenta.Id, papel: PapelActivo.TenantDeOrigen);
            await using var proveedor = AplicacionLecturasInbound.Crear(Cadena, cuenta.Id, cuenta.Usuario, sesion,
                new AlcanceDatosServiceFalso(), _ => { });
            await using var peticion = proveedor.CreateAsyncScope();
            var mediador = peticion.ServiceProvider.GetRequiredService<ISender>();
            var plan = await mediador.Send(new ObtenerPlanDocumentalTecQuery(acceso.Contrato.Id));
            if (cuenta.Id != Tec.Id)
            {
                plan.Should().BeNull();
                continue;
            }
            plan!.SinRequerimientosVisibles.Should().BeTrue();
            plan.Contrato!.CentroId.Should().Be(acceso.Contrato.CentroId);
            plan.Contrato.ParticipacionEnVigor.Should().BeTrue();
            plan.Lectura.Should().Be(consentido ? SituacionLecturaTec.Vigente : SituacionLecturaTec.SinConsentimiento);
            plan.Sujetos.Should().HaveCount(2);
            plan.Sujetos.Single(s => s.SujetoId == acceso.Trabajador).FaltaConfirmarAsignacion.Should().BeFalse();
            plan.Sujetos.Single(s => s.SujetoId == pendiente.Id).FaltaConfirmarAsignacion.Should().BeTrue();
            plan.Sujetos.Should().OnlyContain(s => s.Requerimientos.Count == 0);
        }
    }

    // A08a. Caracterización, no política: el rol y el papel se dan ya resueltos y las funciones de lectura reciben el
    // contexto firmado del mismo actor. Exigir Administrador en SQL (A08b) cambiaría a propósito la primera fila.
    // Mutaciones que sí debe detectar: admitir Consulta en Application o filtrar por el Tenant de origen en SQL.
    // La última fila (OtroTec en su propio Tenant, sin datos sembrados) solo detecta que una función deje de filtrar
    // por el Tenant activo; no mide autoridad.
    [Fact]
    public async Task Las_funciones_SQL_del_Tenant_TEC_devuelven_filas_a_Consulta_que_MediatR_reserva_al_Administrador_efectivo()
    {
        var acceso = await SembrarAccesoAsync(Tce, Tec, "Norte", "Ana");
        var (documento, version, archivo) = await PrepararLecturasAsync(acceso);
        var consulta = await CrearCuentaConsultaAsync();
        foreach (var (cuenta, activo, papel, porMediador, porSql) in new[]
                 {
                     (consulta, Tec.Id, PapelActivo.TenantDeOrigen, false, true),
                     (Tec, Tec.Id, PapelActivo.TenantDeOrigen, true, true),
                     (OtroTec, Tec.Id, PapelActivo.Outbound, true, true),
                     (OtroTec, OtroTec.Id, PapelActivo.TenantDeOrigen, false, false)
                 })
        {
            var sesion = new CurrentUserServiceFalso(cuenta.Usuario, cuenta.Rol, cuenta.Id,
                porOperacion: papel == PapelActivo.Outbound, papel: papel);
            await using var proveedor = AplicacionLecturasInbound.Crear(Cadena, activo, cuenta.Usuario, sesion,
                new AlcanceDatosServiceFalso(), servicios =>
                {
                    servicios.AddSingleton<IFirmanteCredencialAcceso>(new Firmante());
                    servicios.AddSingleton<IAlmacenInformacionCentroInbound>(new Almacen(archivo));
                });
            await using var peticion = proveedor.CreateAsyncScope();
            var db = await AplicacionLecturasInbound.ComprobarContextoAsync(peticion.ServiceProvider, activo, cuenta.Id, cuenta.Usuario);
            var mediador = peticion.ServiceProvider.GetRequiredService<ISender>();
            var contrato = acceso.Contrato.Id;
            var centro = acceso.Contrato.CentroId;
            var requerimientos = await mediador.Send(new ObtenerRequerimientosTecQuery());
            var plan = await mediador.Send(new ObtenerPlanDocumentalTecQuery(contrato));
            (await mediador.Send(new ObtenerPlanDocumentalTecQuery(Guid.NewGuid()))).Should().BeNull();
            var carnes = await mediador.Send(new ObtenerCarnesTecQuery());
            var informacion = await mediador.Send(new ObtenerInformacionCentroTecQuery());
            await using var descarga = await mediador.Send(new DescargarInformacionCentroTecQuery(version));
            if (porMediador)
            {
                var fila = requerimientos.Should().ContainSingle().Which;
                var tarea = plan!.Sujetos.Single().Requerimientos.Single();
                tarea.TipoDocumentoId.Should().Be(acceso.Tipo);
                tarea.RequerimientoId.Should().Be(fila.Id);
                tarea.Tarea.Should().Be(TareaDocumentalTec.Validado);
                (fila.ContratoAccesoId, fila.TipoDocumentoId, fila.SujetoId).Should().Be((contrato, acceso.Tipo, acceso.Trabajador));
                (fila.Veredicto!.DocumentoOrigenId, fila.Veredicto.Estado).Should().Be((documento, EstadoVeredictoTec.Aceptada));
                var carne = carnes.Should().ContainSingle().Which;
                (carne.TenantTceId, carne.CredencialId, carne.TrabajadorId).Should().Be((Tce.Id, acceso.Credencial.Id, acceso.Trabajador));
                informacion.Should().ContainSingle().Which.VersionId.Should().Be(version);
                descarga!.NombreArchivo.Should().Be(archivo.NombreArchivo);
            }
            else
            {
                requerimientos.Should().BeEmpty();
                plan.Should().BeNull();
                carnes.Should().BeEmpty();
                informacion.Should().BeEmpty();
                descarga.Should().BeNull();
            }

            var requisitos = await new LectorRequerimientosTecEnBase(db).RequisitosAsync();
            var veredictos = await new LectorVeredictosTecEnBase(db).VeredictosAsync();
            var credenciales = await new LectorCredencialesTecEnBase(db).CredencialesAsync();
            var lector = new LectorInformacionCentroTecEnBase(db);
            var versiones = await lector.ListarAsync();
            var referencia = await lector.ArchivoAsync(version);
            if (porSql)
            {
                var requisito = requisitos.Should().ContainSingle().Which;
                (requisito.ContratoAccesoId, requisito.CentroId, requisito.TipoDocumentoId).Should().Be((contrato, centro, acceso.Tipo));
                var veredicto = veredictos.Should().ContainSingle().Which;
                (veredicto.ContratoAccesoId, veredicto.DocumentoOrigenId, veredicto.Estado)
                    .Should().Be((contrato, documento, EstadoVeredictoTec.Aceptada));
                var credencial = credenciales.Should().ContainSingle().Which;
                (credencial.CredencialId, credencial.CentroId, credencial.TrabajadorOrigenId)
                    .Should().Be((acceso.Credencial.Id, centro, acceso.Trabajador));
                versiones.Should().ContainSingle().Which.VersionId.Should().Be(version);
                referencia.Should().Be(archivo);
            }
            else
            {
                requisitos.Should().BeEmpty();
                veredictos.Should().BeEmpty();
                credenciales.Should().BeEmpty();
                versiones.Should().BeEmpty();
                referencia.Should().BeNull();
            }

            await ComprobarIngresosAsync(mediador, db, acceso, porMediador, porSql);
        }
    }

    // E08, A-1. Con el mismo contexto firmado, SQL comprueba la versión y el Tenant TEC.
    // La autoridad personal la exige Application: SQL ni ve el papel ni el rol, y admite la escritura directa en las cuatro filas.
    // El papel y el rol efectivo se dan ya resueltos; la fila Inbound no pretende ser un escenario realista, solo aísla la denegación de Application.
    [Theory]
    [InlineData(Roles.Administrador, PapelActivo.TenantDeOrigen, true)]
    [InlineData(Roles.Administrador, PapelActivo.Outbound, true)]
    [InlineData(Roles.Administrador, PapelActivo.Inbound, false)]
    [InlineData(Roles.Consulta, PapelActivo.TenantDeOrigen, false)]
    public async Task El_acuse_SQL_no_exige_la_autoridad_personal_que_exige_el_Command(
        string rol, PapelActivo papel, bool autorizado)
    {
        var acceso = await SembrarAccesoAsync(Tce, Tec, "Norte", "Ana");
        var (_, version, _) = await PrepararLecturasAsync(acceso);
        var externo = papel != PapelActivo.TenantDeOrigen;
        var cuenta = externo ? OtroTec : rol == Roles.Consulta ? await CrearCuentaConsultaAsync() : Tec;
        var sesion = new CurrentUserServiceFalso(cuenta.Usuario, cuenta.Rol, cuenta.Id, porOperacion: externo, papel: papel);
        await using var proveedor = AplicacionLecturasInbound.Crear(Cadena, Tec.Id, cuenta.Usuario, sesion,
            new AlcanceDatosServiceFalso(), _ => { });
        await using var peticion = proveedor.CreateAsyncScope();
        var db = await AplicacionLecturasInbound.ComprobarContextoAsync(peticion.ServiceProvider, Tec.Id, cuenta.Id, cuenta.Usuario);
        var lector = new LectorInformacionCentroTecEnBase(db);
        var handler = new AcusarInformacionCentroCommandHandler(new AutorizacionInbound(sesion), sesion, lector);
        var resultado = await handler.Handle(new AcusarInformacionCentroCommand(version, null, null), CancellationToken.None);
        resultado.EsExitoso.Should().Be(autorizado);
        if (!autorizado)
            resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);

        // El acuse es idempotente. Observamos la escritura antes de repetirla por la función SQL.
        await using var tce = Runtime(Tce);
        var acuses = tce.AcusesInformacionCentro.AsNoTracking().Where(a => a.VersionId == version);
        (await acuses.CountAsync()).Should().Be(autorizado ? 1 : 0);
        var directo = await lector.AcusarAsync(version, null, null);
        directo.EsExitoso.Should().BeTrue();
        var guardado = await acuses.SingleAsync();
        guardado.Id.Should().Be(directo.Valor);
        if (autorizado)
            guardado.Id.Should().Be(resultado.Valor);
        guardado.TenantContratistaId.Should().Be(Tec.Id);
        guardado.UsuarioId.Should().Be(cuenta.Usuario);
        guardado.TenantOrigenId.Should().Be(externo ? cuenta.Id : null);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task El_acuse_relee_la_cuenta_de_origen_aunque_la_sesion_conserve_el_rol(bool externo, bool desactivar)
    {
        var acceso = await SembrarAccesoAsync(Tce, Tec, "Norte", "Ana");
        var (_, version, _) = await PrepararLecturasAsync(acceso);
        var cuenta = externo ? OtroTec : Tec;
        var sesion = new CurrentUserServiceFalso(cuenta.Usuario, cuenta.Rol, cuenta.Id, porOperacion: externo,
            papel: externo ? PapelActivo.Outbound : PapelActivo.TenantDeOrigen);
        await using var proveedor = AplicacionLecturasInbound.Crear(Cadena, Tec.Id, cuenta.Usuario, sesion,
            new AlcanceDatosServiceFalso());
        await using var peticion = proveedor.CreateAsyncScope();
        var db = await AplicacionLecturasInbound.ComprobarContextoAsync(peticion.ServiceProvider, Tec.Id, cuenta.Id, cuenta.Usuario);
        var lector = new LectorInformacionCentroTecEnBase(db);
        var puerta = new AutorizacionInbound(sesion);
        var listado = await new ObtenerInformacionCentroTecQueryHandler(puerta, sesion, lector).Handle(new(), default);
        listado.Should().ContainSingle(f => f.VersionId == version);

        // El contexto del circuito conserva la cuenta y su rol anteriores. Otra petición los cambia en origen.
        await db.Users.AsTracking().SingleAsync(u => u.Id == cuenta.Usuario);
        await db.UserRoles.AsTracking().SingleAsync(r => r.UserId == cuenta.Usuario);
        await using (var cambio = Runtime(cuenta))
        {
            if (desactivar)
                (await cambio.Users.SingleAsync(u => u.Id == cuenta.Usuario)).Desactivar();
            else
            {
                cambio.UserRoles.Remove(await cambio.UserRoles.SingleAsync(r => r.UserId == cuenta.Usuario));
                var consulta = await cambio.Roles.SingleAsync(r => r.Name == Roles.Consulta);
                cambio.UserRoles.Add(new IdentityUserRole<Guid> { UserId = cuenta.Usuario, RoleId = consulta.Id });
            }
            await cambio.SaveChangesAsync();
        }

        var resultado = await new AcusarInformacionCentroCommandHandler(puerta, sesion, lector)
            .Handle(new(version, null, null), default);

        resultado.Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        await using var tce = Runtime(Tce);
        (await tce.AcusesInformacionCentro.AnyAsync(a => a.VersionId == version)).Should().BeFalse();
    }

    private async Task ComprobarIngresosAsync(ISender mediador, CaeManagerDbContext db, Acceso acceso, bool porMediador, bool porSql)
    {
        var desde = Hoy.AddDays(-91);
        var ingresos = await mediador.Send(new ObtenerIngresosTecQuery(desde, Hoy));
        if (porMediador)
        {
            var ingreso = ingresos.Should().ContainSingle().Which;
            (ingreso.TenantTceId, ingreso.CentroId, ingreso.TrabajadorId).Should().Be((Tce.Id, acceso.Contrato.CentroId, acceso.Trabajador));
        }
        else
            ingresos.Should().BeEmpty();

        // El límite inclusivo de 92 días está en el validador y en la función SQL. Mutación: quitarlo de cualquiera de los dos.
        var consultar93 = () => mediador.Send(new ObtenerIngresosTecQuery(desde.AddDays(-1), Hoy));
        (await consultar93.Should().ThrowAsync<ValidationException>()).Which.Errors
            .Should().ContainSingle().Which.ErrorMessage.Should().Contain("92");
        var lector = new LectorIngresosTecEnBase(db);
        var filas = await lector.IngresosAsync(desde, Hoy);
        if (porSql)
        {
            var fila = filas.Should().ContainSingle().Which;
            (fila.TenantTceId, fila.CentroId, fila.TrabajadorOrigenId).Should().Be((Tce.Id, acceso.Contrato.CentroId, acceso.Trabajador));
        }
        else
            filas.Should().BeEmpty();
        (await lector.IngresosAsync(desde.AddDays(-1), Hoy)).Should().BeEmpty("la función no devuelve filas con 93 días");
    }

    private async Task<(Guid Documento, Guid Version, ArchivoInformacionCentroDto Archivo)> PrepararLecturasAsync(Acceso acceso)
    {
        await using var tce = Runtime(Tce);
        var tipo = await tce.TiposDocumento.SingleAsync(t => t.Id == acceso.Tipo);
        var plantilla = PlantillaRequisitos.ParaCentro(acceso.Contrato.CentroId);
        plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
            OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true,
            "Vigente", DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
        tce.PlantillasRequisitos.Add(plantilla);
        var archivo = new ArchivoInformacionCentroDto(Tce.Id, $"{Tce.Id:N}/{Guid.NewGuid():N}.pdf", "Normas.pdf",
            Convert.ToHexString(SHA256.HashData(Contenido)).ToLowerInvariant());
        var normas = DocumentoInformacionCentro.Publicar(acceso.Contrato.CentroId, "Normas", TipoInformacionCentro.InformacionRiesgos,
            ModalidadAcuseInformacion.Leido, new(archivo.ArchivoUrl, archivo.NombreArchivo, archivo.HuellaSha256),
            Tce.Usuario, DateTime.UtcNow, Hoy);
        tce.DocumentosInformacionCentro.Add(normas);
        await tce.SaveChangesAsync();

        // La evidencia del escenario ya está aceptada. El Documento del Tenant TEC debe ser el de esa misma evidencia.
        var evidencia = await tce.EvidenciasInbound.SingleAsync(e => e.ContratoAccesoId == acceso.Contrato.Id);
        await using var tec = Runtime(Tec);
        var propio = new TipoDocumento("Formación PRL", null, false, 0, AmbitoAplicacion.Trabajador,
            sensibilidad: SensibilidadDocumental.DatosPersonales);
        tec.TiposDocumento.Add(propio);
        tec.ParametrosSistema.Add(new ParametroSistema(30, 7));
        tec.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(Tec.Usuario, "v1", DateTime.UtcNow));
        tec.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(Tce.Id, Tec.Usuario, DateTime.UtcNow));
        tec.Documentos.Add(Documento.DeTrabajador(acceso.Trabajador, propio.Id, Hoy.AddDays(-5),
            VigenciaDocumento.VenceEl(Hoy.AddDays(30)), $"{Tec.Id:N}/formacion.pdf", idReservado: evidencia.DocumentoOrigenId));
        await tec.SaveChangesAsync();
        return (evidencia.DocumentoOrigenId, normas.VersionVigente.Id, archivo);
    }

    private async Task<Sesion> CrearCuentaConsultaAsync()
    {
        var consulta = new Sesion(Tec.Tenant, Roles.Consulta);
        var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>().UseNpgsql(Cadena).Options;
        await using var db = new CaeManagerDbContext(opciones, new EphemeralDataProtectionProvider(),
            new TenantActualAmbiental { TenantId = Tec.Id });
        var correo = $"{consulta.Usuario:N}@caemanager.local";
        db.Users.Add(new ApplicationUser
        {
            Id = consulta.Usuario,
            TenantId = Tec.Id,
            NombreCompleto = "Consulta de prueba",
            UserName = correo,
            NormalizedUserName = correo.ToUpperInvariant(),
            Email = correo,
            NormalizedEmail = correo.ToUpperInvariant(),
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString()
        });
        var rol = await db.Roles.SingleAsync(r => r.Name == Roles.Consulta);
        db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = consulta.Usuario, RoleId = rol.Id });
        await db.SaveChangesAsync();
        return consulta;
    }

    private static readonly byte[] Contenido = [1, 2, 3];

    private sealed class Almacen(ArchivoInformacionCentroDto esperado) : IAlmacenInformacionCentroInbound
    {
        public Task<Stream> AbrirAsync(ArchivoInformacionCentroDto archivo, CancellationToken cancellationToken = default)
        {
            archivo.Should().Be(esperado);
            return Task.FromResult<Stream>(new MemoryStream(Contenido));
        }
    }

    private sealed class Firmante : IFirmanteCredencialAcceso
    {
        public IReadOnlyList<string> Firmar(CredencialParaFirmar credencial) => ["QR de prueba"];
        public CredencialVerificada? Verificar(string? token) => throw new NotSupportedException();
        public IReadOnlyList<ClavePublicaCredencial> ClavesPublicasVigentes() => throw new NotSupportedException();
    }
}
