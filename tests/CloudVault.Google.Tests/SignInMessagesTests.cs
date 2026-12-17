using CloudVault.Core.Google.Auth;
using Xunit;

namespace CloudVault.Google.Tests;

public class SignInMessagesTests
{
    private static string Msg(Exception e, string client) => SignInMessages.For(e, client, s => s);

    [Fact] public void A_timeout_on_the_shared_sign_in_says_it_may_be_full_and_points_to_the_own_client_path()
    {
        var m = Msg(new OperationCanceledException(), SignInMessages.BuiltIn);
        Assert.Contains("may be full", m); Assert.Contains("own Google OAuth client", m);
    }
    [Fact] public void Access_denied_on_the_shared_sign_in_covers_both_cancelling_and_being_full()
    {
        var m = Msg(new Exception("Error:\"access_denied\", Description:\"\""), SignInMessages.BuiltIn);
        Assert.StartsWith("Google did not allow the sign-in. If you did not cancel it yourself", m); Assert.Contains("100 people", m);
    }
    [Theory]
    [InlineData("This app has exceeded the user cap")] [InlineData("100 user limit reached")] [InlineData("Sign-in with Google temporarily disabled")]
    public void A_user_limit_message_from_Google_is_reported_as_the_demo_tier_being_full(string google)
        => Assert.Equal(SignInMessages.DemoFull, Msg(new InvalidOperationException(google), SignInMessages.BuiltIn));
    [Fact] public void The_user_s_own_client_gets_plain_messages_with_no_demo_tier_talk()
    {
        Assert.Equal("Sign-in was cancelled or timed out.", Msg(new OperationCanceledException(), SignInMessages.Own));
        Assert.DoesNotContain("100", Msg(new Exception("access_denied"), SignInMessages.Own));
    }
    [Fact] public void Other_errors_pass_through_the_redactor()
        => Assert.Equal("[x]", SignInMessages.For(new Exception("boom"), SignInMessages.BuiltIn, _ => "[x]"));
}
