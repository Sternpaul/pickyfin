using System;
using System.Collections.Generic;
using System.Linq;
using Pickyfin.Server.Data.Models;

namespace Pickyfin.Server.Library
{
    public class SimilarityEngine
    {
        public double CalculateSimilarity(MovieMetadata source, MovieMetadata target)
        {
            if (!source.IsClassified || !target.IsClassified)
                return 0.0;

            double score = 0.0;

            // 1. Subcategory overlap (30%)
            score += source.SubcategorySet.Jaccard(target.SubcategorySet) * 0.30;

            // 2. Mood overlap (20%)
            score += source.MoodSet.Jaccard(target.MoodSet) * 0.20;

            // 3. Theme overlap (15%)
            score += source.ThemeSet.Jaccard(target.ThemeSet) * 0.15;

            // 4. Director/Cast overlap (10%)
            score += CalculateCrewSimilarity(source, target) * 0.10;

            // 5. Narrative style match (10%)
            if (string.Equals(source.NarrativeStyle, target.NarrativeStyle, StringComparison.OrdinalIgnoreCase))
                score += 0.10;

            // 6. Era proximity (5%)
            score += CalculateEraProximity(source.ReleaseYear, target.ReleaseYear) * 0.05;

            // 7. Rating/Acclaim proximity (5%)
            score += CalculateAcclaimProximity(source.Acclaim, target.Acclaim) * 0.05;

            // 8. Intensity match (5%)
            if (string.Equals(source.Intensity, target.Intensity, StringComparison.OrdinalIgnoreCase))
                score += 0.05;

            // 9. Pacing and ending: how it feels to watch
            if (source.Pacing is not null && string.Equals(source.Pacing, target.Pacing, StringComparison.OrdinalIgnoreCase)) score += 0.03;
            if (source.Ending is not null && string.Equals(source.Ending, target.Ending, StringComparison.OrdinalIgnoreCase)) score += 0.03;

            // 10. Crowd: TMDB's viewers liked these together (either direction)
            if (CrowdLinked(source, target)) score += 0.12;

            // 10b. Two series: their kinds of TV (sitcom, procedural…). Never between a series and a film,
            // so film-to-film and series-to-film scores are unchanged by them.
            if (source.IsSeries && target.IsSeries)
                score += source.SeriesKindSet.Jaccard(target.SeriesKindSet) * 0.15;

            // 11. v1.5.14: TMDB keyword overlap — objective precision signal.
            if (KeywordWeight > 0)
                score += source.KeywordSet.Jaccard(target.KeywordSet) * KeywordWeight;

            return Math.Min(1.0, score); // Range: 0.0 to 1.0
        }

        /// <summary>
        /// TMDB's viewers liked these together. Movie and TV ids are separate number ranges at TMDB
        /// (movie 1396 is not show 1396), so only titles of the same kind can be linked.
        /// </summary>
        public static bool CrowdLinked(MovieMetadata a, MovieMetadata b) =>
            a.Kind == b.Kind
            && ((b.TmdbId is { } bt && a.RecSet.Contains(bt)) || (a.TmdbId is { } at && b.RecSet.Contains(at)));

        // Keyword weight for similarity (set by PlaylistEngine per config; default 0 = off).
        public double KeywordWeight { get; set; } = 0.0;

        /// <summary>The keyword weight the rows, the admin page's related titles and the TV app's all use.</summary>
        public const double StandardKeywordWeight = 0.10;

        /// <summary>
        /// Keeps each title's people between calls. Only for one pass over titles that don't change
        /// meanwhile (the TV app's related titles go through every pair once); off by default, as
        /// a long-lived engine would keep every title it was ever given.
        /// </summary>
        public System.Collections.Concurrent.ConcurrentDictionary<MovieMetadata, HashSet<string>>? CrewCache { get; set; }

        private HashSet<string> Crew(MovieMetadata m)
        {
            if (CrewCache?.TryGetValue(m, out var known) == true) return known;
            var crew = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(m.Director)) foreach (var d in m.Director.Split(',')) crew.Add(d.Trim());
            if (!string.IsNullOrWhiteSpace(m.Cast)) foreach (var c in m.Cast.Split(',')) crew.Add(c.Trim());
            CrewCache?.TryAdd(m, crew);
            return crew;
        }

        private double CalculateCrewSimilarity(MovieMetadata a, MovieMetadata b)
        {
            var crewA = Crew(a);
            var crewB = Crew(b);

            if (crewA.Count == 0 || crewB.Count == 0) return 0.0;

            var intersection = crewA.Count <= crewB.Count ? crewA.Count(crewB.Contains) : crewB.Count(crewA.Contains);
            
            // Just one shared actor/director is a strong signal, so we don't use strict Jaccard here.
            // Let's cap at 3 shared people for a 1.0 score.
            return Math.Min(1.0, intersection / 3.0);
        }

        private double CalculateEraProximity(int? yearA, int? yearB)
        {
            if (!yearA.HasValue || !yearB.HasValue) return 0.0;
            
            int diff = Math.Abs(yearA.Value - yearB.Value);
            
            if (diff <= 3) return 1.0;
            if (diff <= 10) return 0.7;
            if (diff <= 20) return 0.3;
            return 0.0;
        }

        private double CalculateAcclaimProximity(double scoreA, double scoreB)
        {
            if (scoreA <= 0 || scoreB <= 0) return 0.0;
            
            double diff = Math.Abs(scoreA - scoreB);
            
            if (diff <= 1) return 1.0;
            if (diff <= 3) return 0.5;
            return 0.0;
        }
    }
}
