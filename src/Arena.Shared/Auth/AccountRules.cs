namespace Arena.Shared.Auth
{
    /// <summary>
    /// What a valid username and password look like. Shared so the game can
    /// check a form before sending it; the web service always checks again.
    /// </summary>
    public static class AccountRules
    {
        public const int UsernameMinLength = 3;
        public const int UsernameMaxLength = 16;
        public const int PasswordMinLength = 8;

        /// <summary>Long enough for any passphrase, short enough that hashing it can't be used to tie up the server.</summary>
        public const int PasswordMaxLength = 128;

        /// <summary>Returns why the username isn't allowed, or null if it is.</summary>
        public static string? UsernameProblem(string? username)
        {
            if (username == null || username.Length < UsernameMinLength || username.Length > UsernameMaxLength)
                return $"Username must be {UsernameMinLength}–{UsernameMaxLength} characters.";

            foreach (char c in username)
            {
                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
                if (!allowed)
                    return "Username may only use letters, digits and _.";
            }

            return null;
        }

        /// <summary>Returns why the password isn't allowed, or null if it is.</summary>
        public static string? PasswordProblem(string? password)
        {
            if (password == null || password.Length < PasswordMinLength)
                return $"Password must be at least {PasswordMinLength} characters.";
            if (password.Length > PasswordMaxLength)
                return $"Password must be at most {PasswordMaxLength} characters.";
            return null;
        }

        /// <summary>
        /// The form used to compare usernames, so "Benny" and "benny" can't both
        /// exist. Usernames are plain ASCII, so upper-casing is enough.
        /// </summary>
        public static string Normalize(string username) => username.ToUpperInvariant();
    }
}
