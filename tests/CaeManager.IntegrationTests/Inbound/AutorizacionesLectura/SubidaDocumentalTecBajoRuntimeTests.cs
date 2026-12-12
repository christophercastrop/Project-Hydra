using System.Data;
using System.Data.Common;
using CaeManager.Application.Common;
using CaeManager.Application.DependencyInjection;
using CaeManager.Application.Inbound.AutorizacionesLectura.Commands.SubirDocumentoRequerimientoTec;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Inbound.ContratosAcceso.Commands.DecidirAsignacionTrabajador;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.Requisitos;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.DependencyInjection;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using CaeManager.IntegrationTests.Arranque;
using CaeManager.Web.Features.Inbound.TenantTec.Servicios;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PdfSharp.Pdf;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public class SubidaDocumentalTecBajoRuntimeTests : EscenarioAccesoInbound
{
    private readonly AlmacenDeSiembraInboundEnMemoria _almacen = new();

    [Fact]
    public async Task X2_el_Tenant_TCE_del_contrato_y_las_asignaciones_comparten_una_instantanea()
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var observador = new ObservadorDeInstantanea();
        await using var proveedor = Aplicacion(Tec, observador);
        using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();

        var filas = await emisor.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false));

        filas.Should().ContainSingle().Which.SujetoId.Should().Be(fila.SujetoId);
        observador.Lecturas.Select(l => l.Origen).Should().BeEquivalentTo(
            ["app_inbound_tec_requerimientos", "app_inbound_tec_contratos_vinculados", "AsignacionesTrabajadorContratoAcceso"]);
        observador.Lecturas.Select(l => l.Transaccion).Distinct().Should().ContainSingle();
        observador.Lecturas.Should().OnlyContain(l => l.Aislamiento == IsolationLevel.RepeatableRead);
    }

    private sealed class ObservadorDeInstantanea : DbCommandInterceptor
    {
        public List<(string Origen, Guid Transaccion, IsolationLevel Aislamiento)> Lecturas { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            foreach (var origen in new[] { "app_inbound_tec_requerimientos", "app_inbound_tec_contratos_vinculados", "AsignacionesTrabajadorContratoAcceso" })
            {
                if (!command.CommandText.Contains(origen, StringComparison.Ordinal))
                    continue;

                var transaccion = eventData.Context?.Database.CurrentTransaction
                    ?? throw new InvalidOperationException($"Lectura de {origen} fuera de la instantánea.");
                Lecturas.Add((origen, transaccion.TransactionId, transaccion.GetDbTransaction().IsolationLevel));
            }
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_asignacion_rechazada_no_da_requerimientos_ni_permite_alta_o_renovacion(bool conDocumento)
    {
        var fila = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        await using var proveedor = Aplicacion(Tec);
        if (conDocumento)
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            await using var alta = proveedor.CreateAsyncScope();
            (await SubirAsync(alta.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Subido);
        }

        await using var tec = Runtime(Tec);
        var asignacion = await tec.AsignacionesTrabajadorContratoAcceso.SingleAsync();
        await using (var tce = Runtime(Tce))
        {
            var decision = await new DecisorAsignacionTrabajadorTceEnBase(tce)
                .DecidirAsync(fila.ContratoAccesoId, asignacion.Id, confirmar: false, superarCupo: false);
            decision.Should().Be(RespuestaDecisionAsignacion.RechazadaTrasConfirmar);
        }

        using var tenantTec = AmbitoTenantExplicito.Establecer(Tec.Id);
        await using var ambito = proveedor.CreateAsyncScope();
        var emisor = ambito.ServiceProvider.GetRequiredService<ISender>();
        (await emisor.Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false))).Should().BeEmpty();
        var llamadas = _almacen.Llamadas;
        var intento = await emisor.Send(new SubirDocumentoRequerimientoTecCommand(
            fila.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
            Hoy, Hoy.AddYears(2), $"{Tec.Id:N}/intento.pdf", null));
        intento.Error.Should().Be(SubirDocumentoRequerimientoTecErrores.SujetoNoAsignado);
        (await SubirAsync(ambito.ServiceProvider, fila.Id)).Resultado.Should().Be(ResultadoSubidaTec.Error);
        _almacen.Llamadas.Should().Be(llamadas);
        (await tec.Documentos.CountAsync()).Should().Be(conDocumento ? 1 : 0);
    }

    [Fact]
    public async Task Un_contrato_de_otro_Tenant_TEC_no_admite_subida_ni_renovacion()
    {
        var propio = await PrepararAsync(Tce, Tec, "Norte", "Ana");
        var ajeno = await PrepararAsync(OtroTce, OtroTec, "Sur", "Luis");
        await using var proveedor = Aplicacion(Tec);

        await RechazarAsync();
        await ComprobarAsync(null);

        using (AmbitoTenantExplicito.Establecer(Tec.Id))
        await using (var ambito = proveedor.CreateAsyncScope())
        {
            var resultado = await SubirAsync(ambito.ServiceProvider, propio.Id);
            resultado.Resultado.Should().Be(ResultadoSubidaTec.Subido, resultado.Mensaje);
        }
        var archivo = _almacen.Archivos.Keys.Should().ContainSingle().Which;
        archivo.Should().StartWith($"{Tec.Id:N}/");
        await using var lectura = Runtime(Tec);
        var vigente = await lectura.Documentos.AsNoTracking().SingleAsync();
        vigente.TrabajadorId.Should().Be(propio.SujetoId);
        vigente.ArchivoUrl.Should().Be(archivo);
        vigente.FechaVencimiento.Should().Be(Hoy.AddYears(1));

        // Ya existe un Documento vigente del mismo sujeto y tipo propio. Una subida aceptada lo renovaría.
        await RechazarAsync();
        await ComprobarAsync(vigente);

        async Task RechazarAsync()
        {
            using var tenant = AmbitoTenantExplicito.Establecer(Tec.Id);
            await using var ambito = proveedor.CreateAsyncScope();
            var servicios = ambito.ServiceProvider;
            var llamadas = _almacen.Llamadas;
            var respuesta = await SubirAsync(servicios, ajeno.Id);
            respuesta.Resultado.Should().Be(ResultadoSubidaTec.Error);
            respuesta.Mensaje.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Mensaje);

            // Saltar la pantalla y cambiar solo el contrato, o enviar la clave ajena completa.
            foreach (var fila in new[] { propio, ajeno })
            {
                var intento = await servicios.GetRequiredService<ISender>().Send(new SubirDocumentoRequerimientoTecCommand(
                    ajeno.ContratoAccesoId, fila.TipoDocumentoId, fila.Sujeto, fila.SujetoId,
                    Hoy, Hoy.AddYears(2), $"{Tec.Id:N}/intento.pdf", null));
                intento.EsFallido.Should().BeTrue();
                intento.Error.Codigo.Should().Be(SubirDocumentoRequerimientoTecErrores.RequisitoNoEncontrado.Codigo);
            }
            _almacen.Llamadas.Should().Be(llamadas, "el rechazo precede incluso a la apertura del archivo");
        }

        async Task ComprobarAsync(Documento? anterior)
        {
            await using var tec = Runtime(Tec);
            await using var otroTec = Runtime(OtroTec);
            await using var tce = Runtime(Tce);
            await using var otroTce = Runtime(OtroTce);
            (await otroTec.Documentos.AnyAsync()).Should().BeFalse();
            (await otroTce.SenalesInbound.AnyAsync()).Should().BeFalse();
            var documentos = await tec.Documentos.ToListAsync();
            var senales = await tce.SenalesInbound.ToListAsync();
            if (anterior is null)
            {
                documentos.Should().BeEmpty();
                senales.Should().BeEmpty();
                _almacen.Archivos.Should().BeEmpty();
                return;
            }

            var actual = documentos.Should().ContainSingle().Which;
            (actual.Id, actual.Version, actual.ArchivoUrl).Should().Be((anterior.Id, anterior.Version, anterior.ArchivoUrl));
            actual.SustituidoPorDocumentoId.Should().BeNull();
            _almacen.Archivos.Keys.Should().Equal(anterior.ArchivoUrl!);
            var senal = senales.Should().ContainSingle().Which;
            (senal.ContratoAccesoId, senal.TenantOrigenId, senal.ObjetoId).Should().Be((propio.ContratoAccesoId, Tec.Id, anterior.Id));
        }
    }

    private async Task<RequerimientoTecDto> PrepararAsync(Sesion tce, Sesion tec, string zona, string nombre)
    {
        var acceso = await SembrarAccesoAsync(tce, tec, zona, nombre);
        await using (var destino = Runtime(tce))
        {
            var tipo = await destino.TiposDocumento.SingleAsync(t => t.Id == acceso.Tipo);
            var plantilla = PlantillaRequisitos.ParaCentro(acceso.Contrato.CentroId);
            plantilla.AnadirRequisito(tipo, null, new AtributosRequisito(
                OrigenRequisito.PropioTenant, ModoVigenciaRequisito.LaPoneElDocumento, null, null, true,
                "Vigente", DestinatarioRequisito.Todos, TiposContratacion.Todos, [], AmbitoDocumentoRequisito.GeneralTec));
            destino.PlantillasRequisitos.Add(plantilla);
            await destino.SaveChangesAsync();
        }
        await using (var origen = Runtime(tec))
        {
            origen.TiposDocumento.Add(new TipoDocumento("Formación PRL", null, false, 0, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales));
            origen.ParametrosSistema.Add(new ParametroSistema(30, 7));
            origen.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(tec.Usuario, "v1", DateTime.UtcNow));
            origen.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(tce.Id, tec.Usuario, DateTime.UtcNow));
            await origen.SaveChangesAsync();
        }

        await using var proveedor = Aplicacion(tec);
        await using var ambito = proveedor.CreateAsyncScope();
        var contexto = ambito.ServiceProvider.GetRequiredService<CaeManagerDbContext>();
        (await contexto.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync()).Should().Be("cae_app_runtime");
        var filas = await ambito.ServiceProvider.GetRequiredService<ISender>().Send(new ObtenerRequerimientosTecQuery(ConVeredictos: false));
        var fila = filas.Should().ContainSingle().Which;
        (fila.ContratoAccesoId, fila.TipoDocumentoId, fila.SujetoId).Should().Be((acceso.Contrato.Id, acceso.Tipo, acceso.Trabajador));
        fila.AdmiteSubida.Should().BeTrue();
        return fila;
    }

    private async Task<RespuestaSubidaTec> SubirAsync(IServiceProvider servicios, Guid requerimiento)
    {
        using var pdf = new PdfDocument();
        pdf.AddPage();
        using var contenido = new MemoryStream();
        pdf.Save(contenido, false);
        contenido.Position = 0;
        var subida = ActivatorUtilities.CreateInstance<SubidaDocumentoTenantTecConBackend>(servicios);
        return await subida.SubirAsync(new(requerimiento, "formacion.pdf", "application/pdf", contenido.Length,
            contenido, Hoy, Hoy.AddYears(1), null));
    }

    private ServiceProvider Aplicacion(Sesion sesion, DbCommandInterceptor? observador = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:CaeManagerDb"] = Cadena,
            ["ConnectionStrings:CaeManagerDbRuntime"] = BaseDatosPostgresDePruebas.CadenaComoRuntime(Cadena),
            ["DataProtection:PermitirClavesSinCifrar"] = "true",
            ["AlmacenamientoArchivos:Ruta"] = Path.Combine(Path.GetTempPath(), $"subida-tec-{Guid.NewGuid():N}")
        });
        builder.Services.AddApplication();
        builder.Services.AddInfrastructure(builder.Configuration, builder.Environment);
        if (observador is not null)
            builder.Services.ConfigureDbContext<CaeManagerDbContext>(opciones => opciones.AddInterceptors(observador));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IClienteActivoSeleccionado, SinTenantSeleccionado>();
        builder.Services.AddSingleton<ICurrentUserService>(sesion.UsuarioActual);
        builder.Services.AddSingleton<ITenantActual>(new TenantActualAmbiental { TenantId = sesion.Id });
        builder.Services.AddSingleton<IActorAuditoria>(new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(sesion.Usuario)));
        builder.Services.AddSingleton<IAlcanceDatosService>(new AlcanceDatosServiceFalso());
        builder.Services.AddSingleton<IEmailService>(new ArnesPilotoOutbound.EspiaDeCorreo());
        builder.Services.AddSingleton<IFileStorageService>(_almacen);
        return builder.Services.BuildServiceProvider();
    }
}
