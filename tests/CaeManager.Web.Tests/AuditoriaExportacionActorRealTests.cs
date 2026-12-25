using CaeManager.Application.Auditoria.Queries;
using CaeManager.Application.Common;
using CaeManager.Application.Usuarios.Queries.ObtenerNombreCuenta;
using CaeManager.Domain.Auditoria;
using CaeManager.Web.Features.Auditoria.Recursos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using System.Globalization;
using CaeManager.Web.Features.Auditoria;
using ClosedXML.Excel;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CaeManager.Web.Tests;

/// <summary>
/// La exportación de Auditoría es la copia que sale de la aplicación: con una impersonación no atribuye la acción solo al
/// Usuario simulado. «Usuario» lleva al simulado y «Actor real» a quien estaba detrás del teclado; sin impersonación, la
/// segunda celda queda vacía.
/// </summary>
public class AuditoriaExportacionActorRealTests
{
    private static readonly Guid Simulado = Guid.NewGuid();
    private static readonly Guid Real = Guid.NewGuid();
    private static readonly Guid Ajeno = Guid.NewGuid();
    private static readonly Guid SinLecturaRegistrada = Guid.NewGuid();

    // El localizador real sobre los resx del módulo, como lo resuelve el contenedor en producción.
    private static readonly IStringLocalizer<TextosAuditoria> Textos =
        new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider().GetRequiredService<IStringLocalizer<TextosAuditoria>>();

    [Fact]
    public async Task Con_un_Usuario_simulado_el_Excel_nombra_al_Actor_real_en_su_propia_columna()
    {
        var hoja = await ExportarAsync(
            Fila("RegistroAcceso", "EntradaRegistrada", Simulado, Real),
            Fila("Trabajador", "Creado", Real, Real),
            Fila("Empresa", "Creado", Real, null));

        hoja.Cell(1, 5).GetString().Should().Be("Actor real");
        (hoja.Cell(2, 4).GetString(), hoja.Cell(2, 5).GetString()).Should().Be(("Marta Ruiz", "Pablo Soto"));
        (hoja.Cell(3, 4).GetString(), hoja.Cell(3, 5).GetString()).Should().Be(("Pablo Soto", string.Empty), "sin impersonación no se repite");
        (hoja.Cell(4, 4).GetString(), hoja.Cell(4, 5).GetString()).Should().Be(("Pablo Soto", string.Empty), "fila anterior a la columna");
    }

    [Fact]
    public async Task Un_Actor_real_que_Identity_no_resuelve_sale_sin_nombre_y_sin_decir_que_esta_eliminado()
    {
        var hoja = await ExportarAsync(Fila("CredencialAcceso", "CredencialRevocada", Simulado, Ajeno));

        hoja.Cell(2, 5).GetString().Should().Be("Nombre no disponible");
    }

    [Fact]
    public async Task Un_Actor_real_cuya_lectura_privilegiada_no_quedo_registrada_sale_como_nombre_no_disponible_y_no_vacio()
    {
        var hoja = await ExportarAsync(Fila("RegistroAcceso", "SalidaRegistrada", Simulado, SinLecturaRegistrada));

        hoja.Cell(2, 5).GetString().Should().Be("Nombre no disponible", "una celda vacía se leería como «sin impersonación»");
    }

    [Fact]
    public async Task El_rotulo_del_Actor_real_no_disponible_sale_en_el_idioma_de_quien_exporta()
    {
        var anterior = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("ca-ES");
        try
        {
            var hoja = await ExportarAsync(Fila("CredencialAcceso", "CredencialRevocada", Simulado, Ajeno));

            hoja.Cell(2, 5).GetString().Should().Be("Nom no disponible");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Las_cabeceras_dicen_que_con_impersonacion_la_columna_de_usuario_es_el_Usuario_simulado()
    {
        var hoja = await ExportarAsync(Fila("Trabajador", "Creado", Real, Real));

        Enumerable.Range(1, 7).Select(c => hoja.Cell(1, c).GetString()).Should().Equal(
            "Fecha (hora peninsular)", "Entidad", "Acción", "Usuario (en una impersonación, el Usuario simulado)", "Actor real",
            "Tipo registrado", "Identificador del registro");
        hoja.Name.Should().Be("Auditoría");
    }

    [Fact]
    public async Task Entidad_y_accion_salen_con_el_rotulo_de_la_pantalla_y_nunca_con_el_nombre_interno()
    {
        var hoja = await ExportarAsync(
            Fila("RegistroAcceso", "EntradaRegistrada", Simulado, Real),
            Fila(RegistroAuditoria.EntidadTipoComprobacionCredencial, "CredencialComprobada", Real, Real),
            Fila("EntidadSinRotulo", "AccionSinRotulo", Real, Real));

        (hoja.Cell(2, 2).GetString(), hoja.Cell(2, 3).GetString()).Should().Be(("Registro de acceso", "Entrada registrada"));
        (hoja.Cell(3, 2).GetString(), hoja.Cell(3, 3).GetString()).Should().Be(("Comprobación de una credencial de acceso", "Credencial comprobada"));
        (hoja.Cell(4, 2).GetString(), hoja.Cell(4, 3).GetString()).Should().Be(("Otro tipo de registro", "Otra acción"),
            "un valor sin rótulo no se enseña con su identificador interno");
    }

    [Fact]
    public async Task Un_tipo_sin_rotulo_conserva_en_el_Excel_el_tipo_registrado_exacto_y_el_identificador_del_registro()
    {
        var sinRotulo = Fila("EntidadSinRotulo", "Modificado", Real, Real);
        var sistema = Fila("DelegacionTenant", "Creado", null, null);

        var hoja = await ExportarAsync(sinRotulo, sistema);

        (hoja.Cell(2, 2).GetString(), hoja.Cell(2, 6).GetString(), hoja.Cell(2, 7).GetString())
            .Should().Be(("Otro tipo de registro", "EntidadSinRotulo", sinRotulo.EntidadId.ToString()),
                "la copia de auditoría tiene que decir qué registro cambió aunque la pantalla no tenga rótulo para su tipo");
        (hoja.Cell(3, 6).GetString(), hoja.Cell(3, 7).GetString())
            .Should().Be(("DelegacionTenant", sistema.EntidadId.ToString()));
    }

    [Fact]
    public async Task En_catalan_un_tipo_sin_rotulo_tambien_conserva_el_tipo_registrado_y_el_identificador()
    {
        var anterior = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("ca-ES");
        try
        {
            var asignacion = Fila("AsignacionCartera", "Creado", Real, Real);

            var hoja = await ExportarAsync(asignacion);

            (hoja.Cell(2, 6).GetString(), hoja.Cell(2, 7).GetString())
                .Should().Be(("AsignacionCartera", asignacion.EntidadId.ToString()), "el valor técnico no se traduce");
            hoja.Cell(2, 2).GetString().Should().NotBe("AsignacionCartera", "la columna Entidad sigue llevando el rótulo");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Un_Usuario_cuya_lectura_privilegiada_no_quedo_registrada_sale_como_nombre_no_disponible_y_no_vacio()
    {
        var hoja = await ExportarAsync(
            Fila("Trabajador", "Creado", SinLecturaRegistrada, null),
            Fila("CredencialAcceso", "CredencialRevocada", SinLecturaRegistrada, Real));

        hoja.Cell(2, 4).GetString().Should().Be("Nombre no disponible", "la pantalla y la columna Actor real lo rotulan así");
        (hoja.Cell(3, 4).GetString(), hoja.Cell(3, 5).GetString()).Should().Be(("Nombre no disponible", "Pablo Soto"));
    }

    [Fact]
    public async Task En_catalan_el_Usuario_cuyo_nombre_no_se_sirve_sale_con_el_rotulo_catalan()
    {
        var anterior = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("ca-ES");
        try
        {
            var hoja = await ExportarAsync(Fila("Trabajador", "Creado", SinLecturaRegistrada, null));

            hoja.Cell(2, 4).GetString().Should().Be("Nom no disponible");
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task En_catalan_las_cabeceras_y_los_rotulos_salen_en_catalan()
    {
        var anterior = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("ca-ES");
        try
        {
            var hoja = await ExportarAsync(Fila("RegistroAcceso", "SalidaRegistrada", Simulado, Real));

            Enumerable.Range(1, 7).Select(c => hoja.Cell(1, c).GetString()).Should().Equal(
                "Data (hora peninsular)", "Entitat", "Acció", "Usuari (en una impersonació, l'Usuari simulat)", "Actor real",
                "Tipus registrat", "Identificador del registre");
            hoja.Name.Should().Be("Auditoria");
            (hoja.Cell(2, 2).GetString(), hoja.Cell(2, 3).GetString()).Should().Be(("Registre d'accés", "Sortida registrada"));
        }
        finally
        {
            CultureInfo.CurrentUICulture = anterior;
        }
    }

    [Fact]
    public async Task Filtrar_por_la_comprobacion_de_credencial_consta_en_el_rastro_con_su_tipo_y_no_como_otro()
    {
        var registro = new RegistroExportacionFalso();

        await AuditoriaEndpoints.ExportarAsync(RegistroAuditoria.EntidadTipoComprobacionCredencial, null, null, new Mediador([]), registro, Textos, default);

        registro.Criterios.Should().Contain(new KeyValuePair<string, string>("entidad", RegistroAuditoria.EntidadTipoComprobacionCredencial));
    }

    private static RegistroAuditoriaListaDto Fila(string entidad, string accion, Guid? usuario, Guid? actorReal) =>
        new(Guid.NewGuid(), entidad, Guid.NewGuid(), accion, usuario, DateTime.UtcNow, false, false, null, actorReal);

    private static async Task<IXLWorksheet> ExportarAsync(params RegistroAuditoriaListaDto[] filas)
    {
        var resultado = await AuditoriaEndpoints.ExportarAsync(null, null, null, new Mediador(filas), new RegistroExportacionFalso(), Textos, default);

        var flujo = new MemoryStream();
        await resultado.Should().BeOfType<FileStreamHttpResult>().Subject.FileStream.CopyToAsync(flujo);
        flujo.Position = 0;
        return new XLWorkbook(flujo).Worksheet(1);
    }

    private sealed class RegistroExportacionFalso : IRegistroExportacionService
    {
        public IReadOnlyDictionary<string, string> Criterios { get; private set; } = new Dictionary<string, string>();

        public Task RegistrarAsync(string entidadTipo, int filas, IReadOnlyDictionary<string, string> criterios,
            CancellationToken cancellationToken = default)
        {
            Criterios = criterios;
            return Task.CompletedTask;
        }
    }

    private sealed class Mediador(RegistroAuditoriaListaDto[] filas) : IMediator
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            object respuesta = request switch
            {
                ObtenerAuditoriaQuery consulta => new ResultadoPaginado<RegistroAuditoriaListaDto>(
                    consulta.Pagina == 1 ? filas : [], filas.Length, consulta.Pagina, consulta.TamanoPagina),
                ObtenerNombreCuentaQuery { UsuarioId: var id } => NombreDe(id)!,
                _ => throw new NotSupportedException(request.GetType().Name),
            };
            return Task.FromResult((TResponse)respuesta);
        }

        private static NombreCuentaDto? NombreDe(Guid id) =>
            id == SinLecturaRegistrada ? throw new LecturaPrivilegiadaNoRegistradaException("test")
            : id == Simulado ? new NombreCuentaDto("Marta Ruiz", "marta@example.test")
            : id == Real ? new NombreCuentaDto("Pablo Soto", "pablo@example.test")
            : null;

        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task Publish(object notification, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification => Task.CompletedTask;
    }
}
