using System.Text;

namespace CaeManager.Infrastructure.Firmas;

/// <summary>
/// Posición en el archivo del literal hexadecimal /Contents de un diccionario de firma. PDFsharp entrega el valor
/// ya leído, pero no dónde está; aquí se recorre el objeto original desde su posición en la tabla de referencias,
/// sin mirar el /ByteRange, para poder contrastar los dos.
/// </summary>
internal static class LocalizadorContentsFirmaPdf
{
    private enum TipoToken { Fin, AbreDiccionario, CierraDiccionario, AbreMatriz, CierraMatriz, Hexadecimal, Nombre, Otro }

    private readonly record struct Token(TipoToken Tipo, int Inicio, int Fin);

    /// <param name="pdf">El archivo completo.</param>
    /// <param name="posicionObjeto">Posición de «N G obj» del objeto indirecto.</param>
    /// <param name="valorDentroDelCampo">
    /// <c>true</c> si el objeto es el campo y su /V es un diccionario directo; <c>false</c> si el objeto ya es el
    /// diccionario de firma.
    /// </param>
    /// <returns>Desde el «&lt;» hasta el byte siguiente al «&gt;», o <c>null</c> si no hay un único literal hexadecimal.</returns>
    public static (int Inicio, int Fin)? Localizar(byte[] pdf, long posicionObjeto, bool valorDentroDelCampo)
    {
        if (posicionObjeto < 0 || posicionObjeto >= pdf.Length) return null;

        // Cabecera «N G obj»: tres elementos sueltos antes del diccionario.
        var posicion = (int)posicionObjeto;
        for (var i = 0; i < 3; i++)
            if (LeerToken(pdf, ref posicion).Tipo != TipoToken.Otro) return null;

        if (valorDentroDelCampo)
        {
            if (BuscarValor(pdf, posicion, "/V") is not { Tipo: TipoToken.AbreDiccionario } valor) return null;
            posicion = valor.Inicio;
        }

        return BuscarValor(pdf, posicion, "/Contents") is { Tipo: TipoToken.Hexadecimal } contents
            ? (contents.Inicio, contents.Fin)
            : null;
    }

    /// <summary>
    /// Primer elemento del valor de una clave del diccionario que empieza en <paramref name="posicion"/>, sin entrar
    /// en los anidados. Una clave repetida o un diccionario sin cerrar no dan resultado.
    /// </summary>
    private static Token? BuscarValor(byte[] pdf, int posicion, string clave)
    {
        if (LeerToken(pdf, ref posicion).Tipo != TipoToken.AbreDiccionario) return null;

        Token? encontrado = null;
        var profundidad = 1;
        var esperaClave = true;
        var esLaClave = false;
        while (true)
        {
            var token = LeerToken(pdf, ref posicion);
            if (token.Tipo == TipoToken.Fin) return null;

            if (token.Tipo is TipoToken.CierraDiccionario or TipoToken.CierraMatriz)
            {
                if (--profundidad == 0) return encontrado;
                continue;
            }

            if (profundidad == 1)
            {
                if (!esperaClave)
                {
                    if (esLaClave)
                    {
                        if (encontrado is not null) return null;
                        encontrado = token;
                    }
                    esperaClave = true;
                }
                else if (token.Tipo == TipoToken.Nombre)
                {
                    esLaClave = Encoding.ASCII.GetString(pdf, token.Inicio, token.Fin - token.Inicio) == clave;
                    esperaClave = false;
                }
                // Otro elemento donde se espera una clave es el resto de una referencia («5 0 R»).
            }

            if (token.Tipo is TipoToken.AbreDiccionario or TipoToken.AbreMatriz) profundidad++;
        }
    }

    private static Token LeerToken(byte[] pdf, ref int posicion)
    {
        SaltarBlancosYComentarios(pdf, ref posicion);
        var inicio = posicion;
        if (inicio >= pdf.Length) return new Token(TipoToken.Fin, inicio, inicio);

        var siguiente = inicio + 1 < pdf.Length ? pdf[inicio + 1] : (byte)0;
        TipoToken tipo;
        switch (pdf[inicio])
        {
            case (byte)'<' when siguiente == '<':
                posicion += 2;
                tipo = TipoToken.AbreDiccionario;
                break;
            case (byte)'>' when siguiente == '>':
                posicion += 2;
                tipo = TipoToken.CierraDiccionario;
                break;
            case (byte)'<':
                var cierre = Array.IndexOf(pdf, (byte)'>', inicio);
                posicion = cierre < 0 ? pdf.Length : cierre + 1;
                tipo = cierre < 0 ? TipoToken.Fin : TipoToken.Hexadecimal;
                break;
            case (byte)'[':
                posicion++;
                tipo = TipoToken.AbreMatriz;
                break;
            case (byte)']':
                posicion++;
                tipo = TipoToken.CierraMatriz;
                break;
            case (byte)'(':
                SaltarCadena(pdf, ref posicion);
                tipo = TipoToken.Otro;
                break;
            default:
                var esNombre = pdf[inicio] == '/';
                posicion++;
                while (posicion < pdf.Length && !EsBlanco(pdf[posicion]) && !EsDelimitador(pdf[posicion])) posicion++;
                tipo = esNombre ? TipoToken.Nombre : TipoToken.Otro;
                break;
        }

        return new Token(tipo, inicio, posicion);
    }

    /// <summary>Cadena entre paréntesis: admite paréntesis anidados y caracteres escapados.</summary>
    private static void SaltarCadena(byte[] pdf, ref int posicion)
    {
        var abiertos = 0;
        while (posicion < pdf.Length)
        {
            var actual = pdf[posicion++];
            if (actual == '\\') posicion++;
            else if (actual == '(') abiertos++;
            else if (actual == ')' && --abiertos == 0) return;
        }
        posicion = pdf.Length;
    }

    private static void SaltarBlancosYComentarios(byte[] pdf, ref int posicion)
    {
        while (posicion < pdf.Length)
        {
            if (EsBlanco(pdf[posicion]))
            {
                posicion++;
            }
            else if (pdf[posicion] == '%')
            {
                while (posicion < pdf.Length && pdf[posicion] is not ((byte)'\r' or (byte)'\n')) posicion++;
            }
            else
            {
                return;
            }
        }
    }

    private static bool EsBlanco(byte valor) => valor is 0 or 9 or 10 or 12 or 13 or 32;

    private static bool EsDelimitador(byte valor) =>
        valor is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']'
            or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';
}