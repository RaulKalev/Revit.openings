namespace RedeliAvad
{
    /// <summary>Validation status of a managed opening.</summary>
    public enum OpeningStatus
    {
        Aligned,
        NotAligned,
        SourceMoved,
        OpeningMoved,
        HostChanged,
        MissingOpening,
        MissingSource,
        MissingHost,
        SizeMismatch,
        ShapeMismatch,
        Allowed,
        NeedsReview,
        Error
    }

    /// <summary>Coarse severity: drives the status glyph and colour in the manager UI.</summary>
    public enum OpeningStatusSeverity
    {
        Ok,
        Info,
        Warning,
        Error
    }

    /// <summary>Display helpers (Estonian UI texts + severity; colours come from the palette Status.* keys).</summary>
    public static class OpeningStatusInfo
    {
        public static string GetText(OpeningStatus status) => L.T(GetTextEt(status));

        private static string GetTextEt(OpeningStatus status)
        {
            switch (status)
            {
                case OpeningStatus.Aligned: return "Joondatud";
                case OpeningStatus.NotAligned: return "Joondamata";
                case OpeningStatus.SourceMoved: return "Allikas liikunud";
                case OpeningStatus.OpeningMoved: return "Ava liikunud";
                case OpeningStatus.HostChanged: return "Alus muutunud";
                case OpeningStatus.MissingOpening: return "Ava puudub";
                case OpeningStatus.MissingSource: return "Allikas puudub";
                case OpeningStatus.MissingHost: return "Alus puudub";
                case OpeningStatus.SizeMismatch: return "Vale suurus";
                case OpeningStatus.ShapeMismatch: return "Vale kuju";
                case OpeningStatus.Allowed: return "Lubatud";
                case OpeningStatus.NeedsReview: return "Vajab ülevaatust";
                default: return "Viga";
            }
        }

        /// <summary>One or two plain sentences: what the status means and what to do about it.</summary>
        public static string GetHelp(OpeningStatus status) => L.T(GetHelpEt(status));

        private static string GetHelpEt(OpeningStatus status)
        {
            switch (status)
            {
                case OpeningStatus.Aligned: return "Kõik on korras: ava on õiges kohas ja õige suurusega.";
                case OpeningStatus.NotAligned: return "Ava ei ole enam redeli ja seina ristumiskohas. „Paranda“ nihutab selle õigesse kohta.";
                case OpeningStatus.SourceMoved: return "Kaablirenni on pärast ava loomist liigutatud. „Paranda“ viib ava redeli juurde.";
                case OpeningStatus.OpeningMoved: return "Ava ennast on liigutatud. „Paranda“ viib selle tagasi redeli ja seina ristumiskohta.";
                case OpeningStatus.HostChanged: return "Sein või tala on muutunud. „Paranda“ sobitab ava uue asukohaga.";
                case OpeningStatus.MissingOpening: return "Ava on mudelist kustutatud. „Taasloo“ teeb selle uuesti, „Näita plaanil“ näitab, kus see oli.";
                case OpeningStatus.MissingSource: return "Kaablirenn on kustutatud. Kui ava pole enam vaja, kustuta see.";
                case OpeningStatus.MissingHost: return "Sein või tala puudub (või link pole laaditud). Kontrolli linki või kustuta ava.";
                case OpeningStatus.SizeMismatch: return "Ava on redeli jaoks liiga väike. „Paranda“ teeb selle õigeks suuruseks.";
                case OpeningStatus.ShapeMismatch: return "Ava kuju ei sobi redeliga.";
                case OpeningStatus.Allowed: return "Märgitud lubatuks – haldur ei kontrolli seda ava, kuni märge eemaldatakse.";
                case OpeningStatus.NeedsReview: return "Mudel on muutunud. Vajuta „Värskenda“, et ava uuesti kontrollida.";
                default: return "Ava andmeid ei õnnestunud lugeda. Proovi „Värskenda“ või eemalda seos.";
            }
        }

        public static OpeningStatusSeverity GetSeverity(OpeningStatus status)
        {
            switch (status)
            {
                case OpeningStatus.Aligned: return OpeningStatusSeverity.Ok;
                case OpeningStatus.Allowed: return OpeningStatusSeverity.Info;
                case OpeningStatus.NeedsReview:
                case OpeningStatus.SourceMoved:
                case OpeningStatus.OpeningMoved:
                case OpeningStatus.HostChanged:
                case OpeningStatus.SizeMismatch:
                case OpeningStatus.ShapeMismatch:
                case OpeningStatus.NotAligned: return OpeningStatusSeverity.Warning;
                default: return OpeningStatusSeverity.Error; // Missing*, Error
            }
        }
    }
}
