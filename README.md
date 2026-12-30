Custom Web Browser for Educational Purposes
This web browser is designed as an entry point into a secure online learning environment. It's built using WPF + WebView2, .NET, and Windows.
Features
This browser provides a unique set of features that enhance the online learning experience. It's now open-sourced, allowing the community to contribute and improve it.
Requirements
To build and run this project, you'll need:

.NET SDK (set the version your project targets)
Windows 10 or 11
WebView2 Runtime (already present on Windows 11 and machines with current Edge)

Build Instructions

Install .NET.
Use the following command to build the project:
If your machine has Edge/WebView2: dotnet publish -c release -r win-x64 --self-contained false -p:AssemblyName=YourAppName -o ./publish
If your machine doesn't have Edge/WebView2: dotnet publish -c release -r win-x64 --self-contained true -p:AssemblyName=YourAppName -o ./publish


Replace the app name with your desired name.
The output will be in the ./publish directory.

License
This project is licensed under GPL-3.0. See the LICENSE file for more information.