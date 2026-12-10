using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[AllowAnonymous]
public sealed class SignedOutModel : PageModel;
