using CaeManager.Application.Auditoria;
using CaeManager.Application.Centros;
using CaeManager.Application.Common;
using CaeManager.Application.Comunicaciones;
using CaeManager.Application.Dashboard;
using CaeManager.Application.Dashboard.Queries;
using CaeManager.Application.Reclamaciones.Commands.EnviarReclamacion;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Comunicaciones;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Integraciones;
using CaeManager.Domain.Reclamaciones;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Repositories;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CaeManager.IntegrationTests.Reclamaciones;

public partial class ReclamacionDocumentalTests
{
    [Theory]
    [InlineData(false, 2, false)]
    [InlineData(true, 2, true)]
    [InlineData(true, 2, false)]
    [InlineData(false, 24, false)]
    [InlineData(true, 24, true)]
    [InlineData(true, 24, false)]
    public async Task Registro_fallido_baja_y_reintento_sin_segundo_correo(bool buzon, int horas, bool historico)
    {
        using var reloj = RelojDePrueba.FijarEn(_instante);
        var enero = new MesCuadroDireccion(2027, 1);
        var salida = enero.FinUtc.AddHours(-12);
        var baja = salida.AddMinutes(1);
        var usuario = Guid.NewGuid();
        var actor = new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(usuario));
        var actual = new TenantActualAmbiental { TenantId = _tenant };
        var proteccion = new EphemeralDataProtectionProvider();
        var fechas = new FechasDeEnvio { Ahora = enero.InicioUtc };
        CaeManagerDbContext Abrir()
        {
            var opciones = new DbContextOptionsBuilder<CaeManagerDbContext>()
                .UseNpgsql(_cadenaConexion)
                .AddInterceptors(new AuditoriaInterceptor(actor), new TenantSelladoInterceptor(actual), fechas)
                .Options;
            return new CaeManagerDbContext(opciones, proteccion, actual);
        }

        var conversacion = new Conversacion("Documentación pendiente", _clienteId);
        var documento = Documento.DeTrabajador(_trabajadorId, _tipoDocumentoId,
            DiaDeNegocio.Hoy().AddMonths(-10), VigenciaDocumento.VenceEl(DiaDeNegocio.Hoy().AddMonths(1)));
        var otro = Empresa.CrearComoCliente("Otra empresa S.L.", GenerarCifValido(900), false, null, null);
        Guid centroId;
        Guid controlId;
        await using (var siembra = Abrir())
        {
            var empresaId = await siembra.Centros.Where(c => c.Id == _centroId).Select(c => c.EmpresaId).SingleAsync();
            var centro = new Centro(_clienteId, empresaId, "Pendiente de registro");
            var control = new Centro(otro.Id, empresaId, "Control");
            centroId = centro.Id;
            controlId = control.Id;
            siembra.Empresas.Add(otro);
            siembra.Documentos.Add(documento);
            siembra.Centros.AddRange(centro, control);
            foreach (var sede in new[] { centro, control })
                siembra.Entry(sede).Property(c => c.CreadoEnUtc).CurrentValue = enero.InicioUtc;
            if (buzon)
            {
                siembra.ConexionesIntegracion.Add(new ConexionIntegracion("cae@empresa.test", "Buzón CAE"));
                siembra.Conversaciones.Add(conversacion);
            }
            await siembra.SaveChangesAsync();
        }

        var smtp = new EmailServiceFalso();
        var mediator = new MediatorFalso(conversacion.Id);
        async Task<Result> EnviarAsync()
        {
            await using var contexto = Abrir();
            var auditoria = new RegistroAccesoDatoSensibleRepository(contexto, NullLogger<RegistroAccesoDatoSensibleRepository>.Instance);
            var registro = new RegistroExportacionService(actor, auditoria);
            var salidas = new RegistroSalidaAceptada(auditoria, actor, actual);
            mediator.AntesDeEnviar = mensaje =>
            {
                if (historico)
                    return registro.RegistrarSalidaAsync(mensaje.Origen, mensaje.ConexionIntegracionId,
                        mensaje.Destinatarios, mensaje.Copia, mensaje.Adjuntos);

                mensaje.EnvioReclamacionId.Should().NotBeNull();
                return salidas.RegistrarAsync(ActorAuditoria.Normal(usuario), _tenant, null, mensaje.EnvioReclamacionId,
                    salida, confirmada: true, NullLogger.Instance);
            };
            var servicio = new RegistroEnvioReclamacionService(contexto, smtp, new ReclamacionDocumentalRepository(contexto),
                new CurrentUserServiceFalso(usuario), new CorreoDelActorRealFalso(null), mediator,
                NullLogger<RegistroEnvioReclamacionService>.Instance, contexto, new EnvioReclamacionRepository(contexto), contexto, salidas);
            return await servicio.EnviarYRegistrarAsync(new TitularReclamacion(_clienteId, "Prueba", AmbitoAplicacion.Cliente),
                [documento.Id], ["prueba@example.invalid"], "Documentación", "Pendiente", default);
        }

        fechas.Ahora = salida;
        fechas.FallarRegistro = true;
        var primero = await EnviarAsync();
        primero.EsFallido.Should().BeTrue();
        primero.Error.Codigo.Should().Be(RegistroEnvioReclamacionService.CodigoRegistroFallido);
        fechas.FallarRegistro.Should().BeFalse();
        fechas.Ahora = baja;
        await using (var contexto = Abrir())
        {
            (await contexto.ReclamacionesDocumentales.AnyAsync()).Should().BeFalse();
            var envio = await contexto.EnviosReclamacion.SingleAsync();
            envio.ReclamacionDocumentalId.Should().BeNull();
            if (buzon)
                envio.ConversacionId.Should().Be(conversacion.Id);
            else
                envio.Entregados.Should().ContainSingle();
            // El servicio consulta el reloj del sistema. Dejar un minuto para ejecutar el
            // reintento, mientras que los dos extremos auditados sí distan 24 h exactas.
            contexto.Entry(envio).Property(e => e.IniciadoEnUtc).CurrentValue = DateTime.UtcNow.AddHours(-horas).AddMinutes(1);
            var centros = await contexto.Centros.Where(c => c.Id == centroId || c.Id == controlId).ToListAsync();
            centros.Should().HaveCount(2);
            foreach (var centro in centros)
            {
                centro.MarcarComoEliminado(usuario);
                contexto.Entry(centro).Property(c => c.EliminadoEnUtc).CurrentValue = baja;
            }
            await contexto.SaveChangesAsync();
        }

        fechas.Ahora = salida.AddHours(horas);
        (await EnviarAsync()).EsExitoso.Should().BeTrue();
        smtp.Enviados.Should().HaveCount(buzon ? 0 : 1);
        mediator.VecesLlamado.Should().Be(buzon ? 1 : 0);

        await using var lectura = Abrir();
        var reclamacion = await lectura.ReclamacionesDocumentales.SingleAsync();
        (await lectura.EnviosReclamacion.SingleAsync()).ReclamacionDocumentalId.Should().Be(reclamacion.Id);
        var vida = new VidaDeRegistro { CreadoEnUtc = enero.InicioUtc, EstaEliminado = true, EliminadoEnUtc = baja };
        CentroMedido[] medidos = [
            new(centroId, _clienteId, "Pendiente de registro", vida, ViaAltaCentro.Outbound),
            new(controlId, otro.Id, "Control", vida, ViaAltaCentro.Outbound),
        ];
        var actividad = await AltasDeCentro.LeerActividadAsync(lectura, _tenant, medidos,
            enero.InicioUtc, enero.FinUtc, null, default);
        var altas = AltasDeCentro.Resolver(new MesAMedir(enero, enero.FinUtc), medidos, actividad)!;
        altas.Single(a => a.CentroId == centroId).Motivo.Should().Be(MotivoAltaCentro.ActividadDesconocida);
        altas.Single(a => a.CentroId == controlId).Motivo.Should().Be(historico
            ? MotivoAltaCentro.ActividadDesconocida : MotivoAltaCentro.SinActividad);
    }

    private sealed class FechasDeEnvio : SaveChangesInterceptor
    {
        public DateTime Ahora { get; set; }
        public bool FallarRegistro { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var cambios = eventData.Context!.ChangeTracker;
            if (FallarRegistro && cambios.Entries<ReclamacionDocumental>().Any(e => e.State == EntityState.Added))
            {
                FallarRegistro = false;
                throw new InvalidOperationException("Fallo al registrar la reclamación después del envío.");
            }

            foreach (var fila in cambios.Entries<RegistroAuditoria>().Where(e => e.State == EntityState.Added))
                fila.Property(r => r.FechaUtc).CurrentValue = Ahora;
            return ValueTask.FromResult(result);
        }
    }
}
