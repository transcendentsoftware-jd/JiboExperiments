namespace Jibo.Cloud.Application.Abstractions;

public interface IAccountSearchBackendResolver
{
    SearchBackendSpec? Resolve(string authenticatedAccountId);

    bool IsRobotVoiceEnabled(string authenticatedAccountId) => false;
}
