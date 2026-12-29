Here is the change you asked for:

<<<FILE Models/Comment.cs>>>
<<<SEARCH>>>
    public string Text { get; set; } = "";
<<<REPLACE>>>
    public string Text { get; set; } = "";
    public bool Approved { get; set; }
<<<END>>>

<<<CREATE Models/CommentViewModel.cs>>>
namespace Demo.Models;

public class CommentViewModel
{
    public string Text { get; set; } = "";
    public bool Approved { get; set; }
}
<<<END>>>

Summary: added the Approved flag and a matching view model.
